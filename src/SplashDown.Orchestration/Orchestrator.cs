using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SplashDown.Automation;
using SplashDown.Cloud;
using SplashDown.Cloud.Decisions;
using SplashDown.Cloud.Live;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Safety;
using SplashDown.Screen;

namespace SplashDown.Orchestration;

/// <summary>
/// Nervous system of SplashDown. HUD input events drive a linear, deterministic
/// pipeline: per-window capture -> grounding -> planning -> SafetyPolicy gate ->
/// executor -> SettleWatcher -> re-capture + verification. The orchestrator
/// never calls the executor without a SafetyPolicy decision and never builds
/// raw shell commands; it only forwards already-structured intents.
/// </summary>
public sealed class Orchestrator : IOrchestrator
{
    private readonly IHud _hud;
    private readonly HudAdapter _hudAdapter;
    private readonly IGroundingService _grounding;
    private readonly ICloudPlanner _planner;
    private readonly ISafetyPolicy _safetyPolicy;
    private readonly IActionExecutor _executor;
    private readonly ISettleWatcher _settleWatcher;
    private readonly IVerificationService _verification;
    private readonly IWindowProvider _windowProvider;
    private readonly ExclusionList _exclusion;
    private readonly ILocalIntentRouter _localRouter;
    private readonly IRunLog? _runLog;
    private readonly IGeminiLiveSessionFactory? _liveSessionFactory;
    private readonly IGoalJudge? _judge;
    private readonly Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>>? _judgeTiebreaker;
    private readonly IRescuePlanner? _rescuePlanner;
    private readonly IAudioPlayer? _audioPlayer;
    private readonly Func<string>? _getSpeakRepliesMode;
    private readonly Func<bool>? _isLivePreferred;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly IFileLookup _fileLookup;
    private readonly IFileAgent? _fileAgent;
    private readonly IUiElementFinder? _uiElementFinder;
    private readonly IShortcutCatalog? _shortcutCatalog;
    private readonly IAppApiCatalog? _appApiCatalog;
    private readonly IAppAgentPlanner? _appAgentPlanner;
    private readonly Func<(string Name, string ControlType)?>? _focusedControlReader;
    private readonly TimeSpan _turnStallTimeout;
    private readonly TimeSpan _liveCooldown;
    private readonly TimeSpan _minPostActionSettle;
    private readonly TimeSpan _minTurnLatencyForStreamedGuard;
    private readonly TimeSpan _launchPollInterval;
    private readonly TimeSpan _launchWindowTimeout;
    private readonly TimeSpan _launchPaintSettleDelay;

    private const int MaxPlannerAttempts = 3;
    private const int MaxSteps = 25;
    private const int MaxLiveActions = 35;
    private const int MaxLiveTurns = 45;
    private const int MaxLiveEvents = 800;
    private const int MaxLiveFrames = 16;
    private const int MaxLiveConsecutiveFailures = 3;
    private const int MaxLiveContextElements = 30;
    private const int MaxLiveTagTableItems = 30;
    private const int MaxLiveContextNameLength = 50;
    private const int MaxLiveHelpTextLength = 45;
    private const int MaxLiveStateSummaryLength = 40;
    private const int MaxOpenWindows = 10;
    private const int MaxOpenWindowEntryLength = 60;
    private const int MaxRestBatchSteps = 5;
    private const int MinUsableTargetWidth = 200;
    private const int MinUsableTargetHeight = 150;
    private const int MinUsableTargetCaptureBytes = 1024;
    private const int MinLaunchedWindowPaintBytes = 2048;
    private const string LaunchWindowTimeoutMessage =
        "Launched app, but no window appeared within 5s.";
    private const string TargetWindowClosedMessage = "Target window closed.";
    private const int MaxLivePlainTextNudges = 4;
    private const int MaxLiveJudgeRejections = 2;
    private const int MaxLiveWorkingNotes = 8;
    private const int MaxLiveWorkingNoteLength = 500;
    private const double BrowserTabBarMaxNormalizedY = 0.08d;
    private const double TabSwitchChangeThreshold = 0.20d;
    private const double RepeatClickRadiusPixels = 15d;
    private const int MaxConsecutiveIdenticalClicks = 2;
    private const string LiveAlreadySelectedTabNote =
        "That tab is already active/selected. Do NOT click it again — interact with controls inside the page or call wait(2) if loading.";
    private const string LiveRepeatedClickError =
        "You already clicked that exact control twice in a row. Stop clicking it — pick a different control, call wait(2) if the page is loading, or call done(summary) if finished.";
    private const string LivePingPongBlockedError =
        "You are alternating between the same two actions without progress. Stop repeating — dismiss any open popup/menu first (click OK or press Esc), or use find_ui / Ctrl+F / a different control.";
    private const int SearchThrottleMaxOpens = 2;
    private const int SearchThrottleWindowSeconds = 8;
    private const int SameHostThrottleWindowSeconds = 60;
    private const double WhitespaceClickSnapRadiusPixels = 18d;
    private const string LivePlainTextNudge =
        "Tool step completed. Inspect the new screenshot and updated tags: either call the next tool (such as type_into_tag/type_text) OR call done(summary) if the entire goal is visibly complete.";
    private const string LiveJudgeRejectionError =
        "Visual Judge confirmed the goal is NOT visibly achieved on screen yet. Check the updated tags and finish the remaining step(s) or call cannot_do(reason).";
    private const string LiveJudgeRejectionErrorFirst =
        "Visual Judge confirmed the goal is NOT visibly achieved on screen yet. Inspect the latest screenshot and message thread: complete any missing step, wait or re-check if a reply was just submitted, or call done(summary) with the full answer.";
    private const string HardGoalGuidance =
        "[Planner Strategy: complex multi-step goal — check tabs systematically and scroll down before switching]";
    private static readonly Regex DesktopStartVerbRegex = new(
        @"\b(?:open|launch|start|run|search|google|bing|browse|visit|lock|sleep|restart|shutdown|shut\s+down|go\s+to)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex KnownDesktopAppRegex = new(
        @"\b(?:word|notepad|calc|calculator|edge|chrome|paint|explorer|settings|clock)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ScreenInteractionVerbRegex = new(
        @"\b(?:click|tap|double-click|right-click|press|type|drag|scroll|select)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ExplicitAiChatPermissionRegex = new(
        @"\b(?:the\s+ai|ask\s+(?:the\s+)?ai|send\s+(?:to\s+)?(?:the\s+)?ai)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex GenericAiChatTargetRegex = new(
        @"^(message|ask|chat with)\s+(the\s+)?ai\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ConsultPlannerTimeout = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan LiveTurnTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FocusSettleDelay = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan WindowSwitchDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DefaultLaunchPollInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan DefaultLaunchWindowTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultLaunchPaintSettleDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultTabPaintSettleDelay = TimeSpan.FromMilliseconds(800);

    /// <summary>Per-attempt planner timeout (exposed for tests).</summary>
    public static TimeSpan PlannerAttemptTimeout => PerAttemptTimeout;

    private readonly object _sync = new();
    private readonly object _receiptsSync = new();
    private readonly Queue<QueuedPrompt> _pendingPrompts = new();
    private readonly SemaphoreSlim _promptSignal = new(0);
    private readonly List<ExecutionReceipt> _receipts = new();

    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _currentExecutionCts;
    private TaskCompletionSource<bool>? _pendingConfirmation;
    private Task? _loopTask;
    private bool _started;
    private DateTimeOffset _liveCooldownUntil = DateTimeOffset.MinValue;
    private bool _lastWasShellHotkey;

    public Orchestrator(
        IHud hud,
        IGroundingService grounding,
        ICloudPlanner planner,
        ISafetyPolicy safetyPolicy,
        IActionExecutor executor,
        ISettleWatcher settleWatcher,
        IVerificationService verification,
        IWindowProvider windowProvider,
        ExclusionList? exclusionList = null,
        ILocalIntentRouter? localRouter = null,
        IRunLog? runLog = null,
        IGeminiLiveSessionFactory? liveSessionFactory = null,
        Func<bool>? isLivePreferred = null,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? liveCooldown = null,
        TimeSpan? minPostActionSettle = null,
        IGoalJudge? judge = null,
        IRescuePlanner? rescuePlanner = null,
        IAudioPlayer? audioPlayer = null,
        Func<string>? getSpeakRepliesMode = null,
        TimeSpan? launchPollInterval = null,
        TimeSpan? launchWindowTimeout = null,
        TimeSpan? launchPaintSettleDelay = null,
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>>? judgeTiebreaker = null,
        IFileLookup? fileLookup = null,
        IFileAgent? fileAgent = null,
        TimeSpan? turnStallTimeout = null,
        IUiElementFinder? uiElementFinder = null,
        IShortcutCatalog? shortcutCatalog = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<(string Name, string ControlType)?>? focusedControlReader = null,
        IAppApiCatalog? appApiCatalog = null,
        TimeSpan? minTurnLatencyForStreamedGuard = null,
        IAppAgentPlanner? appAgentPlanner = null)
    {
        _hud = hud ?? throw new ArgumentNullException(nameof(hud));
        _hudAdapter = new HudAdapter(_hud);
        _grounding = grounding ?? throw new ArgumentNullException(nameof(grounding));
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _safetyPolicy = safetyPolicy ?? throw new ArgumentNullException(nameof(safetyPolicy));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _settleWatcher = settleWatcher ?? throw new ArgumentNullException(nameof(settleWatcher));
        _verification = verification ?? throw new ArgumentNullException(nameof(verification));
        _windowProvider = windowProvider ?? throw new ArgumentNullException(nameof(windowProvider));
        _exclusion = exclusionList ?? new ExclusionList();
        _localRouter = localRouter ?? new LocalIntentRouter();
        _runLog = runLog;
        _liveSessionFactory = liveSessionFactory;
        _judge = judge;
        _judgeTiebreaker = judgeTiebreaker;
        _rescuePlanner = rescuePlanner;
        _audioPlayer = audioPlayer;
        _getSpeakRepliesMode = getSpeakRepliesMode;
        _isLivePreferred = isLivePreferred;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayAsync ?? ((delay, token) => Task.Delay(delay, token));
        _fileLookup = fileLookup ?? new LocalFileLookup();
        _fileAgent = fileAgent;
        _uiElementFinder = uiElementFinder;
        _shortcutCatalog = shortcutCatalog;
        _focusedControlReader = focusedControlReader;
        _appApiCatalog = appApiCatalog;
        _appAgentPlanner = appAgentPlanner;
        _turnStallTimeout = turnStallTimeout ?? TimeSpan.FromSeconds(25);
        if (_turnStallTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(turnStallTimeout),
                "Turn stall watchdog timeout must be positive.");
        }

        _liveCooldown = liveCooldown ?? TimeSpan.FromMinutes(5);
        if (_liveCooldown <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(liveCooldown), "Live cooldown must be positive.");
        }

        _minPostActionSettle = minPostActionSettle ?? TimeSpan.Zero;
        if (_minPostActionSettle < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minPostActionSettle),
                "Post-action settle delay must not be negative.");
        }

        _minTurnLatencyForStreamedGuard = minTurnLatencyForStreamedGuard ?? TimeSpan.Zero;
        if (_minTurnLatencyForStreamedGuard < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minTurnLatencyForStreamedGuard),
                "Streamed batch guard latency must not be negative.");
        }

        _launchPollInterval = launchPollInterval ?? DefaultLaunchPollInterval;
        if (_launchPollInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(launchPollInterval),
                "Launch poll interval must be positive.");
        }

        _launchWindowTimeout = launchWindowTimeout ?? DefaultLaunchWindowTimeout;
        if (_launchWindowTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(launchWindowTimeout),
                "Launch window timeout must be positive.");
        }

        _launchPaintSettleDelay = launchPaintSettleDelay ?? DefaultLaunchPaintSettleDelay;
        if (_launchPaintSettleDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(launchPaintSettleDelay),
                "Launch paint settle delay must not be negative.");
        }
    }

    /// <summary>Clears the Live fallback cooldown after settings/key changes.</summary>
    public void ResetLiveCooldown()
    {
        _liveCooldownUntil = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// Retained for API compatibility. Live sessions are created fresh for
    /// every prompt, so there is no warm session left to reset.
    /// </summary>
    public void ResetLiveSession()
    {
    }

    private async Task<ILiveSession> ConnectLiveSessionAsync(
        GeminiLiveOptions options,
        CancellationToken ct)
    {
        var session = _liveSessionFactory!.Create(options);
        try
        {
            await session.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await CloseAndDisposeLiveSessionAsync(session).ConfigureAwait(false);
            throw;
        }

        return session;
    }

    private static async Task CloseAndDisposeLiveSessionAsync(ILiveSession session)
    {
        try
        {
            await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Session already gone.
        }

        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Disposal is best-effort.
        }
    }

    /// <summary>
    /// "Always" speaks every reply, "When spoken to" only speaks answers to
    /// voice prompts (typed prompts stay silent), and "Off" never speaks.
    /// </summary>
    private bool ShouldSpeakReply(bool isVoicePrompt)
    {
        var mode = SpeakRepliesMode.Normalize(_getSpeakRepliesMode?.Invoke());
        return mode switch
        {
            SpeakRepliesMode.Always => true,
            SpeakRepliesMode.Off => false,
            _ => isVoicePrompt
        };
    }

    private bool IsPlannerAvailable =>
        _planner is not IPlannerAvailability availability || availability.IsAvailable;

    public event Action<string>? StatusChanged;

    public event Action<ExecutionReceipt>? ReceiptProduced;

    public IReadOnlyList<ExecutionReceipt> Receipts
    {
        get
        {
            lock (_receiptsSync)
            {
                return _receipts.ToArray();
            }
        }
    }

    public Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (_started)
            {
                throw new InvalidOperationException("Orchestrator is already running.");
            }

            _started = true;
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }

        _hud.PromptSubmitted += OnPromptSubmitted;
        _hud.StopRequested += OnStopRequested;
        _hud.ConfirmationDecided += OnConfirmationDecided;
        _hud.SettingsRequested += OnSettingsRequested;

        _loopTask = Task.Run(() => RunLoopAsync(_runCts.Token));

        _runLog?.Log("start", $"plannerAvailable={IsPlannerAvailable}");
        // First-run/idle nudge: if no key is configured, say so plainly once.
        var idle = IsPlannerAvailable
            ? StatusNarrator.For(StatusPhase.Ready)
            : StatusNarrator.For(StatusPhase.ReadyNoKey);
        RaiseStatus(idle);
        _hudAdapter.SetIdle(idle);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _audioPlayer?.Stop();
        if (!_started)
        {
            return;
        }

        UnsubscribeHud();

        CancellationTokenSource? runCts;
        TaskCompletionSource<bool>? confirmation;
        lock (_sync)
        {
            runCts = _runCts;
            _runCts = null;
            confirmation = _pendingConfirmation;
            _pendingConfirmation = null;
            _currentExecutionCts?.Cancel();
        }

        confirmation?.TrySetCanceled();
        try
        {
            runCts?.Cancel();
        }
        catch
        {
            // Already disposed/cancelled.
        }

        var loop = _loopTask;
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
            catch
            {
                // The loop already reported unexpected failures through status.
            }
        }

        _loopTask = null;
        runCts?.Dispose();
        _runLog?.Log("stop", "orchestrator stopped");
        RaiseStatus(StatusNarrator.For(StatusPhase.Stopped));
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _promptSignal.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            while (TryDequeuePrompt(out var queued))
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await ProcessPromptAsync(queued, ct).ConfigureAwait(false);
            }
        }
    }

    private Task ProcessPromptAsync(string command, CancellationToken loopCt)
    {
        return ProcessPromptAsync(new QueuedPrompt(command), loopCt);
    }

    private async Task ProcessPromptAsync(QueuedPrompt queued, CancellationToken loopCt)
    {
        var command = queued.Text;
        var isVoicePrompt = queued.VoicePcm is { Length: > 0 };

        // A new prompt must never overlap audio still playing from the
        // previous prompt (fresh Live session, but shared audio device).
        _audioPlayer?.Stop();

        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(loopCt);
        lock (_sync)
        {
            _currentExecutionCts = executionCts;
        }

        var ct = executionCts.Token;
        var terminalHandled = false;
        var phase = "prompt";

        try
        {
            ct.ThrowIfCancellationRequested();
            _runLog?.ClearLastError();
            _runLog?.Log("prompt", $"command=\"{Truncate(command, 200)}\"");
            var captureCopy = StatusNarrator.For(StatusPhase.Capture);
            _hudAdapter.SetRunning(captureCopy);
            RaiseStatus(captureCopy);

            IReadOnlyList<ActionIntent> intents;
            CapturedFrame before;
            var targetHwnd = IntPtr.Zero;
            IReadOnlyList<UIElement>? groundings = null;

            if (!isVoicePrompt &&
                _localRouter.TryRoute(command, out var localIntents) &&
                localIntents.Count > 0)
            {
                // Local-first: a known simple directive never calls the cloud
                // planner, so it works offline. It still goes through the
                // mandatory SafetyPolicy gate and execute/settle/verify pipeline.
                phase = "capture";
                intents = localIntents;
                _runLog?.Log("route", "local");
                _runLog?.Log(
                    "plan",
                    $"source=local intents={intents.Count} " +
                    $"types={string.Join(',', intents.Select(intent => intent.ActionType))}");

                // Best-effort baseline capture for verification; local commands
                // must not be blocked by a missing target window.
                var (captured, hwnd) = CaptureTargetWindow(IntPtr.Zero);
                before = captured ?? EmptyFrame();
                targetHwnd = hwnd;
                LogCapture("local", captured, hwnd);

                var working = StatusNarrator.For(StatusPhase.Execute);
                _hudAdapter.SetRunning(working);
                RaiseStatus(working);
            }
            else
            {
                phase = "plan";
                if (!IsPlannerAvailable)
                {
                    // Fail fast: missing key is terminal for this command, not a
                    // retry loop. The pill stays usable for later commands.
                    terminalHandled = true;
                    _runLog?.Log("plan", "planner unavailable (no key)");
                    _runLog?.Log("result", "status=no-key");
                    var noKey = StatusNarrator.For(StatusPhase.NoKey);
                    RaiseStatus(noKey);
                    _hudAdapter.SetIdle(noKey);
                    return;
                }

                await ProcessCloudGoalAsync(
                        command,
                        ct,
                        queued.VoicePcm,
                        isVoicePrompt)
                    .ConfigureAwait(false);
                terminalHandled = true;
                return;
            }

            if (intents.Count == 0)
            {
                terminalHandled = true;
                _runLog?.Log("plan", "planner returned no intents");
                _runLog?.Log("result", "status=transient-failure");
                var transient = StatusNarrator.For(StatusPhase.TransientFailure);
                RaiseStatus(transient);
                _hudAdapter.SetIdle(transient);
                return;
            }

            foreach (var intent in intents)
            {
                ct.ThrowIfCancellationRequested();
                if (intent is null)
                {
                    continue;
                }

                var receipt = await ProcessIntentAsync(intent, before, targetHwnd, groundings, ct, command)
                    .ConfigureAwait(false);
                if (receipt is null)
                {
                    terminalHandled = true;
                    _runLog?.Log("result", "status=transient-failure");
                    var transient = StatusNarrator.For(StatusPhase.TransientFailure);
                    RaiseStatus(transient);
                    _hudAdapter.SetIdle(transient);
                    return;
                }

                RecordReceipt(receipt);

                if (receipt.Status != ActionStatus.Success || !receipt.Verified)
                {
                    terminalHandled = true;
                    var friendly = receipt.Blocked
                        ? StatusNarrator.For(StatusPhase.Blocked)
                        : IsCancellation(receipt)
                            ? StatusNarrator.For(StatusPhase.Stopped)
                            : receipt.Status != ActionStatus.Success
                                ? StatusNarrator.For(StatusPhase.ExecuteFailed)
                                : StatusNarrator.For(StatusPhase.VerifyFailed);
                    var kind = receipt.Status != ActionStatus.Success
                        ? "execute-failed"
                        : "verify-failed";
                    _runLog?.Log(
                        "result",
                        $"status=receipt-failure kind={kind} friendly=\"{friendly}\"");
                    RaiseStatus(friendly);
                    _hudAdapter.SetIdle(friendly);
                    return;
                }

                if (IsSystemPower(intent))
                {
                    terminalHandled = true;
                    _hudAdapter.ShowResult("Done.");
                    _runLog?.Log("result", "status=success reason=system-power");
                    var powerDone = StatusNarrator.For(StatusPhase.Success);
                    RaiseStatus(powerDone);
                    _hudAdapter.SetIdle(powerDone);
                    return;
                }
            }

            terminalHandled = true;
            var done = StatusNarrator.For(StatusPhase.Success);
            _runLog?.Log("result", "status=success");
            RaiseStatus(done);
            _hudAdapter.SetIdle(done);
        }
        catch (OperationCanceledException) when (executionCts.IsCancellationRequested)
        {
            terminalHandled = true;
            _runLog?.Log("result", "status=stopped");
            var stopped = StatusNarrator.For(StatusPhase.Stopped);
            RaiseStatus(stopped);
            _hudAdapter.SetIdle(stopped);
        }
        catch (Exception ex)
        {
            // Keep details in the run log; never surface them to the HUD.
            _runLog?.LogException(phase, ex, "phase=orchestration");
            Debug.WriteLine($"SplashDown orchestration failed: {ex}");
            terminalHandled = true;
            _runLog?.Log("result", "status=transient-failure");
            var transient = StatusNarrator.For(StatusPhase.TransientFailure);
            RaiseStatus(transient);
            _hudAdapter.SetIdle(transient);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_currentExecutionCts, executionCts))
                {
                    _currentExecutionCts = null;
                }

                _pendingConfirmation = null;
            }

            if (!terminalHandled)
            {
                var idle = IsPlannerAvailable
                    ? StatusNarrator.For(StatusPhase.Ready)
                    : StatusNarrator.For(StatusPhase.ReadyNoKey);
                _hudAdapter.SetIdle(idle);
            }
        }
    }

    /// <summary>
    /// Iterative agent loop: capture -> ground -> plan(goal, history) ->
    /// execute/verify -> repeat, until the planner answers/done, the plan is
    /// empty, a safety/verification terminal occurs, the user stops, or the
    /// step cap is reached.
    /// </summary>
    private enum LiveGoalResult
    {
        Completed,
        TerminalHandled,
        FallbackToRest
    }

    private sealed record LiveGoalOutcome(
        LiveGoalResult Result,
        List<string>? History = null,
        IntPtr TargetHwnd = default,
        string? GoalOverride = null);

    private sealed record LiveIntentResult(
        ExecutionReceipt? Receipt,
        LiveGoalOutcome? Terminal,
        bool FrameUpdated = false);

    private sealed record QueuedPrompt(string Text, byte[]? VoicePcm = null);

    /// <summary>
    /// Chooses the hybrid Live actor when eligible, otherwise the REST planner.
    /// Any Live failure falls back to REST so the user's goal still completes.
    /// </summary>
    private static GeminiLiveOptions CreateLiveOptions(bool isVoicePrompt = false)
    {
        return new GeminiLiveOptions
        {
            Tools = SplashDownLiveTools.CreateHybridTools(),
            SystemInstruction = SplashDownLiveTools.BuildHybridSystemInstruction(isVoicePrompt)
        };
    }

    private async Task<TaskDifficulty> ClassifyDifficultySafeAsync(
        string goal,
        CapturedFrame frame,
        CancellationToken ct)
    {
        // Pure greetings and factual questions are never multi-step work:
        // skip the Decision 2 classifier entirely so "hi" or "what is a
        // blackbody" can never be labeled Hard.
        if (IsPureGreetingOrQuestion(goal))
        {
            return TaskDifficulty.Simple;
        }

        try
        {
            return await _judge!
                .ClassifyDifficultyAsync(goal, frame, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _runLog?.LogException("judge", ex, "phase=classify-difficulty");
            return TaskDifficulty.Simple;
        }
    }

    private static bool IsPureGreetingOrQuestion(string? goal)
    {
        var trimmed = goal?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed is "hi" or "hello" or "hey" or "thanks" or "thank you")
        {
            return true;
        }

        // Short factual/knowledge questions are answered directly, never
        // acted on, so they must not be classified as Hard multi-step work.
        if (trimmed.Length > 160)
        {
            return false;
        }

        string[] questionPrefixes =
        [
            "what is", "what's", "who is", "who was", "define", "explain", "how does", "how do"
        ];
        if (!questionPrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return false;
        }

        string[] actionVerbs =
        [
            "search", "open", "click", "type", "send", "on screen", "this"
        ];
        return !actionVerbs.Any(verb => trimmed.Contains(verb, StringComparison.Ordinal));
    }

    private static bool IsExplicitNoActionExplanation(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        string[] explanationCues =
        [
            "i can't",
            "i cannot",
            "i am unable",
            "i'm unable",
            "unable to",
            "cannot complete",
            "can't complete",
            "not possible",
            "need more information",
            "need clarification",
            "need the person's name",
            "need a name",
            "please clarify",
            "could you clarify",
            "who do you mean",
            "which person",
            "which chat"
        ];
        return explanationCues.Any(cue => message.Contains(cue, StringComparison.OrdinalIgnoreCase));
    }

    private async Task DiscardPendingLiveStartupAsync(
        Task<ILiveSession>? sessionTask)
    {
        if (sessionTask is null)
        {
            return;
        }

        try
        {
            var session = await sessionTask.ConfigureAwait(false);
            await CloseAndDisposeLiveSessionAsync(session).ConfigureAwait(false);
        }
        catch
        {
            // The pending connect already failed or was cancelled.
        }
    }

    private async Task CleanupPendingLiveStartupAsync(
        Task<IReadOnlyList<UIElement>>? groundingTask,
        Task<ILiveSession>? sessionTask)
    {
        if (groundingTask is not null)
        {
            try
            {
                await groundingTask.ConfigureAwait(false);
            }
            catch
            {
                // The cancelled startup task owns its own failure.
            }
        }

        await DiscardPendingLiveStartupAsync(sessionTask).ConfigureAwait(false);
    }

    private async Task ProcessCloudGoalAsync(
        string goal,
        CancellationToken ct,
        byte[]? initialVoicePcm = null,
        bool isVoicePrompt = false)
    {
        var liveEligible = _liveSessionFactory is not null &&
                           (_isLivePreferred?.Invoke() ?? true);

        if (isVoicePrompt && (!liveEligible || _utcNow() < _liveCooldownUntil))
        {
            // Voice needs Live; never silently drop the captured audio.
            _runLog?.Log("live", "voice prompt unavailable; live not ready");
            _runLog?.Log("result", "status=service-busy");
            var busy = StatusNarrator.For(StatusPhase.ServiceBusy);
            RaiseStatus(busy);
            _hudAdapter.SetIdle(busy);
            return;
        }

        var liveActive = liveEligible && _utcNow() >= _liveCooldownUntil;
        var difficulty = TaskDifficulty.Simple;
        CapturedFrame? initialFrame = null;
        var initialHwnd = IntPtr.Zero;
        Task<IReadOnlyList<UIElement>>? groundingTask = null;
        Task<ILiveSession>? sessionTask = null;

        if (liveEligible)
        {
            var needsCapture = liveActive || (!isVoicePrompt && _judge is not null);
            if (needsCapture)
            {
                (initialFrame, initialHwnd) = CaptureTargetWindow(IntPtr.Zero);
                if (liveActive)
                {
                    LogCapture("live", initialFrame, initialHwnd);
                }

                if (liveActive && initialFrame is null && CanStartWithoutWindow(goal))
                {
                    initialFrame = EmptyFrame();
                    initialHwnd = IntPtr.Zero;
                    _runLog?.Log(
                        "capture",
                        $"source=desktop startable=true goal=\"{Truncate(goal, 120)}\"");
                }
            }

            if (liveActive && initialFrame is not null)
            {
                // Speed Pass: Live connect and grounding overlap; difficulty
                // stays at the simple default (normal failure threshold) so
                // startup never waits on an extra upfront classification call.
                groundingTask = GroundOrEmptyAsync(initialFrame, ct, initialHwnd);
                sessionTask = ConnectLiveSessionAsync(CreateLiveOptions(isVoicePrompt), ct);
            }
        }

        var effectiveGoal = difficulty == TaskDifficulty.Hard
            ? $"{goal}\n{HardGoalGuidance}"
            : goal;

        if (!liveEligible)
        {
            await ProcessRestGoalAsync(effectiveGoal, ct).ConfigureAwait(false);
            return;
        }

        if (!liveActive)
        {
            _runLog?.Log("live", "cooldown active; using REST planner");
            await ProcessRestGoalAsync(effectiveGoal, ct).ConfigureAwait(false);
            return;
        }

        var outcome = await TryRunLiveHybridGoalAsync(
                initialFrame,
                initialHwnd,
                effectiveGoal,
                difficulty,
                groundingTask,
                sessionTask,
                ct,
                initialVoicePcm,
                isVoicePrompt)
            .ConfigureAwait(false);
        if (outcome.Result == LiveGoalResult.FallbackToRest)
        {
            var restGoal = outcome.GoalOverride ?? effectiveGoal;
            if (isVoicePrompt && string.IsNullOrWhiteSpace(restGoal))
            {
                restGoal = "Complete the user's voice command shown on screen.";
            }

            await ProcessRestGoalAsync(
                    restGoal,
                    ct,
                    outcome.History,
                    outcome.TargetHwnd)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gemini 4 Live actor loop. Every action tool call still goes through
    /// SafetyPolicy -> ActionExecutor -> SettleWatcher -> verification.
    /// </summary>
    private async Task<LiveGoalOutcome> TryRunLiveHybridGoalAsync(
        CapturedFrame? captured,
        IntPtr targetHwnd,
        string goal,
        TaskDifficulty difficulty,
        Task<IReadOnlyList<UIElement>>? groundingTask,
        Task<ILiveSession>? sessionTask,
        CancellationToken ct,
        byte[]? initialVoicePcm = null,
        bool isVoicePrompt = false)
    {
        var history = new List<string>();
        string? EffectiveVoiceGoal() =>
            isVoicePrompt
                ? (string.IsNullOrWhiteSpace(goal)
                    ? "Complete the user's voice command shown on screen."
                    : goal)
                : null;

        if (captured is null)
        {
            if (!CanStartWithoutWindow(goal))
            {
                var cannotSee = StatusNarrator.For(StatusPhase.CannotSeeWindow);
                _runLog?.Log("result", "status=cannot-see-window");
                RaiseStatus(cannotSee);
                _hudAdapter.SetIdle(cannotSee);
                return new LiveGoalOutcome(LiveGoalResult.TerminalHandled);
            }

            captured = EmptyFrame();
            targetHwnd = IntPtr.Zero;
            _runLog?.Log(
                "capture",
                $"source=live-desktop startable=true goal=\"{Truncate(goal, 120)}\"");
        }

        var initialFrame = captured;
        var taskContext = TaskContext.Create(goal, targetHwnd, initialFrame.ProcessName);
        var typeOnlyGoal = IsTypeOnlyGoal(goal);
        var typeOnlyGoalSatisfied = false;
        CapturedFrame latestFrame = initialFrame;
        var lastActionWindowPinChanged = false;
        var pendingDriftFrame = false;
        var framesSent = 0;
        ILiveSession? session = null;
        double groundMs = 0;
        double annotateMs = 0;
        double turnMs = 0;
        double executeMs = 0;
        double settleMs = 0;
        double verifyMs = 0;
        var lastActionWasClickCoords = false;
        IReadOnlySet<string>? latestNewlyAppearedKeys = null;
        HashSet<string>? trackedElementKeys = null;
        IntPtr trackedKeysHwnd = IntPtr.Zero;
        var sentAppApiKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void LogTiming()
        {
            _runLog?.Log(
                "timing",
                $"ground={groundMs:0}ms annotate={annotateMs:0}ms " +
                $"turn={turnMs:0}ms execute={executeMs:0}ms " +
                $"settle={settleMs:0}ms verify={verifyMs:0}ms");
            groundMs = 0;
            annotateMs = 0;
            turnMs = 0;
            executeMs = 0;
            settleMs = 0;
            verifyMs = 0;
        }

        async Task<IReadOnlyList<UIElement>> GroundLiveAsync(
            CapturedFrame frame,
            IntPtr hwnd)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                return await GroundOrEmptyAsync(frame, ct, hwnd).ConfigureAwait(false);
            }
            finally
            {
                watch.Stop();
                groundMs += watch.Elapsed.TotalMilliseconds;
            }
        }

        async Task<AnnotatedFrame> AnnotateLiveAsync(
            CapturedFrame frame,
            IReadOnlyList<UIElement>? grounding,
            IntPtr hwnd,
            bool isBaseline = false)
        {
            var keys = CollectElementIdentityKeys(grounding);
            IReadOnlySet<string>? newlyAppeared = null;
            if (!isBaseline &&
                hwnd != IntPtr.Zero &&
                trackedElementKeys is not null &&
                trackedKeysHwnd == hwnd)
            {
                var diff = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in keys)
                {
                    if (!trackedElementKeys.Contains(key))
                    {
                        diff.Add(key);
                    }
                }

                if (diff.Count > 0)
                {
                    newlyAppeared = diff;
                }
            }

            var watch = Stopwatch.StartNew();
            try
            {
                var annotated = await SetOfMarksAnnotator
                    .AnnotateToJpegAsync(
                        frame,
                        grounding,
                        goal,
                        newlyAppeared,
                        ct)
                    .ConfigureAwait(false);
                trackedElementKeys = keys;
                trackedKeysHwnd = hwnd;
                latestNewlyAppearedKeys = newlyAppeared;
                return annotated;
            }
            finally
            {
                watch.Stop();
                annotateMs += watch.Elapsed.TotalMilliseconds;
            }
        }

        try
        {
            var groundWatch = Stopwatch.StartNew();
            var groundings = groundingTask is not null
                ? await groundingTask.ConfigureAwait(false)
                : await GroundOrEmptyAsync(initialFrame, ct, targetHwnd).ConfigureAwait(false);
            groundWatch.Stop();
            groundMs += groundWatch.Elapsed.TotalMilliseconds;
            var initialAnnotated = await AnnotateLiveAsync(
                    initialFrame,
                    groundings,
                    targetHwnd,
                    isBaseline: true)
                .ConfigureAwait(false);
            var latestTags = initialAnnotated.Tags;
            var latestAnnotatedBytes = initialAnnotated.PngBytes;
            var latestAnnotatedMime = initialAnnotated.MimeType;
            var milestoneFrames = new List<JudgeEvidenceFrame>();
            LogTiming();
            // Per-goal scratchpad: in-memory only, cleared automatically when
            // this goal ends (it is a local variable), never passed to the
            // Judge or written to disk.
            var workingNotes = new List<string>();

            // Snapshot the window we are leaving so the Judge can still see the
            // work done there after switching to the final app.
            void RememberMilestone(IntPtr oldHwnd, IntPtr newHwnd)
            {
                if (oldHwnd == IntPtr.Zero ||
                    oldHwnd == newHwnd ||
                    latestFrame is null ||
                    latestFrame.PngBytes is not { Length: >= MinUsableTargetCaptureBytes } bytes)
                {
                    return;
                }

                var label = string.IsNullOrWhiteSpace(latestFrame.ProcessName)
                    ? $"0x{oldHwnd.ToInt64():X}"
                    : latestFrame.ProcessName;
                milestoneFrames.RemoveAll(frame =>
                    string.Equals(frame.Label, label, StringComparison.OrdinalIgnoreCase));
                milestoneFrames.Add(new JudgeEvidenceFrame(label, bytes));
                while (milestoneFrames.Count > 2)
                {
                    milestoneFrames.RemoveAt(0);
                }
            }

            // A browser tab switch keeps the same window HWND, so keep the
            // previous tab's screenshot as milestone evidence for the Judge.
            void RememberBrowserTabMilestone(CapturedFrame previousFrame)
            {
                if (previousFrame.PngBytes is not { Length: >= MinUsableTargetCaptureBytes } bytes ||
                    string.IsNullOrWhiteSpace(previousFrame.ProcessName))
                {
                    return;
                }

                var label = $"{previousFrame.ProcessName} (previous tab)";
                milestoneFrames.RemoveAll(frame =>
                    string.Equals(frame.Label, label, StringComparison.OrdinalIgnoreCase));
                milestoneFrames.Add(new JudgeEvidenceFrame(label, bytes));
                while (milestoneFrames.Count > 2)
                {
                    milestoneFrames.RemoveAt(0);
                }
            }

            string GetCurrentWindowTitle(IntPtr hwnd)
            {
                return FindWindowByHwnd(hwnd)?.Title ?? string.Empty;
            }

            string GetActiveDestinationText(IntPtr hwnd)
            {
                return string.Join(
                    ' ',
                    new[]
                    {
                        GetCurrentWindowTitle(hwnd),
                        taskContext.CurrentUrl,
                        latestFrame.ProcessName
                    }.Where(value => !string.IsNullOrWhiteSpace(value)));
            }

            string? UpdateChecklistAfterAction(
                ActionIntent intent,
                ExecutionReceipt receipt,
                string? resolvedTargetName,
                CapturedFrame? afterFrame,
                IntPtr afterHwnd,
                string? extraMatchContext = null)
            {
                if (receipt.Status != ActionStatus.Success)
                {
                    return null;
                }

                var actionType = intent.ActionType?.Trim().ToLowerInvariant();
                var parameters = intent.Parameters ?? new Dictionary<string, string>();
                if (actionType == "open_url")
                {
                    taskContext.CurrentUrl = GetParameter(parameters, "url") ?? intent.Target;
                }

                var actionAliases = actionType == "key_combo" &&
                                    string.Equals(GetParameter(parameters, "keys"), "enter", StringComparison.OrdinalIgnoreCase)
                    ? " submit send"
                    : actionType == "key_combo" &&
                      string.Equals(GetParameter(parameters, "keys"), "win+x", StringComparison.OrdinalIgnoreCase)
                        ? " open quick link menu"
                    : string.Empty;

                var matchedText = string.Join(
                    ' ',
                    new[]
                    {
                        resolvedTargetName,
                        actionType,
                        actionAliases,
                        intent.Target,
                        string.Join(' ', parameters.Values),
                        GetParameter(parameters, "url"),
                        GetParameter(parameters, "app"),
                        GetParameter(parameters, "path"),
                        extraMatchContext,
                        taskContext.CurrentUrl,
                        GetCurrentWindowTitle(afterHwnd),
                        afterFrame?.ProcessName
                    }.Where(value => !string.IsNullOrWhiteSpace(value)));
                var matchedIndex = taskContext.FindBestActionMatchIndex(
                    matchedText,
                    out var skippedEarlierIndex);
                var outOfOrderWarning = matchedIndex >= 0 &&
                                        skippedEarlierIndex is { } earlierIndex &&
                                        earlierIndex >= 0 &&
                                        earlierIndex < taskContext.Checklist.Count
                    ? $"Warning: Earlier step '{taskContext.Checklist[earlierIndex].Text}' is still incomplete or unverified — finish it before moving on or finishing."
                    : null;

                if (matchedIndex >= 0)
                {
                    if (receipt.Verified)
                    {
                        taskContext.CompleteChecklistItem(matchedIndex);
                        taskContext.FailedOrUnverifiedSteps.Remove(matchedIndex);
                    }
                    else
                    {
                        taskContext.FailedOrUnverifiedSteps.Add(matchedIndex);
                    }
                }

                if (actionType == "open_url" && receipt.Verified)
                {
                    var firstPendingDestination = taskContext.Checklist.FindIndex(item =>
                        !item.Completed && TaskContext.IsDestinationItem(item));
                    taskContext.CompleteChecklistItem(firstPendingDestination);
                    if (firstPendingDestination >= 0)
                    {
                        taskContext.FailedOrUnverifiedSteps.Remove(firstPendingDestination);
                    }
                }

                return outOfOrderWarning;
            }

            string GetOutcomeTargetOrPixelBucket(ActionIntent intent, CapturedFrame? frame)
            {
                var target = (intent.Target ?? string.Empty).Trim();
                if (target.Length > 0)
                {
                    return "id:" + target;
                }

                var parameters = intent.Parameters ?? new Dictionary<string, string>();
                var rawUrl = GetParameter(parameters, "url");
                if (!string.IsNullOrWhiteSpace(rawUrl))
                {
                    return "url:" + rawUrl.Trim().ToLowerInvariant();
                }

                if (double.TryParse(
                        GetParameter(parameters, "x"),
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var normalizedX) &&
                    double.TryParse(
                        GetParameter(parameters, "y"),
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var normalizedY) &&
                    double.IsFinite(normalizedX) && double.IsFinite(normalizedY))
                {
                    var x = normalizedX * (frame is { Width: > 0 } ? frame.Width : 1000d);
                    var y = normalizedY * (frame is { Height: > 0 } ? frame.Height : 1000d);
                    return $"px:{Math.Floor(x / 16d):0},{Math.Floor(y / 16d):0}";
                }

                return "none";
            }

            async Task CheckUnexpectedWindowDriftAsync()
            {
                if (taskContext.PinnedHwnd == IntPtr.Zero ||
                    _windowProvider is not IForegroundWindowSource foregroundSource)
                {
                    return;
                }

                IntPtr actualHwnd;
                try
                {
                    actualHwnd = foregroundSource.GetForegroundHwnd();
                }
                catch
                {
                    return;
                }

                if (actualHwnd == IntPtr.Zero || actualHwnd == taskContext.PinnedHwnd)
                {
                    return;
                }

                var actualWindow = FindWindowByHwnd(actualHwnd);
                var pinnedWindow = FindWindowByHwnd(taskContext.PinnedHwnd);
                var pinnedProcessName = string.IsNullOrWhiteSpace(taskContext.PinnedProcessName)
                    ? pinnedWindow?.ProcessName
                    : taskContext.PinnedProcessName;
                var sameProcess = actualWindow is not null &&
                                  !string.IsNullOrWhiteSpace(actualWindow.ProcessName) &&
                                  string.Equals(
                                      actualWindow.ProcessName,
                                      pinnedProcessName,
                                      StringComparison.OrdinalIgnoreCase);
                if (sameProcess && IsWindowCapturable(actualHwnd))
                {
                    var sameProcessFrame = CaptureExactWindow(actualHwnd)!;
                    _runLog?.Log(
                        "window",
                        $"sync-foreground from=0x{taskContext.PinnedHwnd.ToInt64():X} " +
                        $"to=0x{actualHwnd.ToInt64():X} reason=same-process-window");
                    RetargetContextTo(actualHwnd);
                    lastActionWindowPinChanged = true;
                    latestFrame = sameProcessFrame;
                    groundings = await GroundLiveAsync(sameProcessFrame, actualHwnd).ConfigureAwait(false);
                    var sameProcessAnnotated = await AnnotateLiveAsync(
                            sameProcessFrame,
                            groundings,
                            actualHwnd)
                        .ConfigureAwait(false);
                    latestTags = sameProcessAnnotated.Tags;
                    latestAnnotatedBytes = sameProcessAnnotated.PngBytes;
                    latestAnnotatedMime = sameProcessAnnotated.MimeType;
                    if (latestAnnotatedBytes is { Length: > 0 } && framesSent < MaxLiveFrames)
                    {
                        await SendLiveFrameAsync(
                                session!,
                                latestAnnotatedBytes,
                                latestAnnotatedMime,
                                ct)
                            .ConfigureAwait(false);
                        framesSent++;
                    }

                    return;
                }

                var pinnedFrame = CaptureExactWindow(taskContext.PinnedHwnd);
                if (pinnedWindow is not null && IsUsableTargetFrame(pinnedFrame))
                {
                    _runLog?.Log(
                        "guard",
                        $"window-drift pinned=0x{taskContext.PinnedHwnd.ToInt64():X} actual=0x{actualHwnd.ToInt64():X}");
                    targetHwnd = taskContext.PinnedHwnd;
                    if (_windowProvider is IWindowFocuser focuser)
                    {
                        focuser.EnsureForeground(taskContext.PinnedHwnd);
                    }

                    latestFrame = pinnedFrame!;
                    groundings = await GroundLiveAsync(latestFrame, taskContext.PinnedHwnd)
                        .ConfigureAwait(false);
                    var pinnedAnnotated = await AnnotateLiveAsync(
                            latestFrame,
                            groundings,
                            taskContext.PinnedHwnd)
                        .ConfigureAwait(false);
                    var previousTagCount = latestTags?.Count ?? 0;
                    latestTags = pinnedAnnotated.Tags;
                    latestAnnotatedBytes = pinnedAnnotated.PngBytes;
                    latestAnnotatedMime = pinnedAnnotated.MimeType;
                    if (pinnedAnnotated.PngBytes is { Length: > 0 })
                    {
                        if (previousTagCount != pinnedAnnotated.Tags.Count)
                        {
                            _runLog?.Log(
                                "window",
                                $"drift-refresh pinned=0x{taskContext.PinnedHwnd.ToInt64():X} " +
                                $"tagsBefore={previousTagCount} tagsAfter={pinnedAnnotated.Tags.Count}");
                        }

                        pendingDriftFrame = true;
                    }

                    return;
                }

                // A closed, minimized, or otherwise uncapturable pin is no
                // longer a safe target. Adopt the valid foreground window.
                var foregroundFrame = CaptureExactWindow(actualHwnd);
                if (!IsUsableTargetFrame(foregroundFrame) || actualWindow is null)
                {
                    taskContext.PinnedHwnd = IntPtr.Zero;
                    taskContext.PinnedProcessName = string.Empty;
                    targetHwnd = IntPtr.Zero;
                    return;
                }

                _runLog?.Log(
                    "window",
                    $"sync-foreground from=0x{taskContext.PinnedHwnd.ToInt64():X} " +
                    $"to=0x{actualHwnd.ToInt64():X} reason=pinned-unavailable");
                RetargetContextTo(actualHwnd);
                var adoptedHwnd = actualHwnd;
                latestFrame = foregroundFrame!;
                lastActionWindowPinChanged = true;
                groundings = await GroundLiveAsync(latestFrame, adoptedHwnd).ConfigureAwait(false);
                var adoptedAnnotated = await AnnotateLiveAsync(latestFrame, groundings, adoptedHwnd)
                    .ConfigureAwait(false);
                latestTags = adoptedAnnotated.Tags;
                latestAnnotatedBytes = adoptedAnnotated.PngBytes;
                latestAnnotatedMime = adoptedAnnotated.MimeType;
                if (latestAnnotatedBytes is { Length: > 0 } && framesSent < MaxLiveFrames)
                {
                    await SendLiveFrameAsync(
                            session!,
                            latestAnnotatedBytes,
                            latestAnnotatedMime,
                            ct)
                        .ConfigureAwait(false);
                    framesSent++;
                }
            }

            void RetargetTo(IntPtr newHwnd)
            {
                if (newHwnd == IntPtr.Zero)
                {
                    return;
                }

                RememberMilestone(targetHwnd, newHwnd);
                targetHwnd = newHwnd;
                var nextWindow = FindWindowByHwnd(newHwnd);
                if (nextWindow is null || newHwnd == taskContext.PinnedHwnd)
                {
                    return;
                }

                // RetargetTo is used after a successful, intentional window
                // transition. The drift guard handles unrelated foreground
                // changes separately and can still restore a valid pin.
                SyncTaskContextPin(newHwnd);
            }

            bool IsWindowCapturable(IntPtr hwnd)
            {
                var window = FindWindowByHwnd(hwnd);
                if (window is null ||
                    window.Width < MinUsableTargetWidth ||
                    window.Height < MinUsableTargetHeight)
                {
                    return false;
                }

                return IsUsableTargetFrame(CaptureExactWindow(hwnd));
            }

            CapturedFrame? CaptureExactWindow(IntPtr hwnd)
            {
                try
                {
                    return _windowProvider.CaptureTarget(candidate =>
                        candidate.Hwnd == hwnd && !_exclusion.IsExcluded(candidate));
                }
                catch
                {
                    return null;
                }
            }

            void SyncTaskContextPin(IntPtr hwnd)
            {
                var window = FindWindowByHwnd(hwnd);
                if (window is null)
                {
                    return;
                }

                taskContext.PinnedHwnd = hwnd;
                taskContext.PinnedProcessName = window.ProcessName;
            }

            CapturedWindow? FindWindowByHwnd(IntPtr hwnd)
            {
                if (hwnd == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    return _windowProvider.Enumerate()
                        .FirstOrDefault(window => window is not null &&
                                                  window.Hwnd == hwnd &&
                                                  !_exclusion.IsExcluded(window));
                }
                catch
                {
                    return null;
                }
            }

            void RetargetContextTo(IntPtr newHwnd)
            {
                if (newHwnd == IntPtr.Zero)
                {
                    return;
                }

                RetargetTo(newHwnd);
                SyncTaskContextPin(newHwnd);
            }

            bool IsExplicitContextSwitch(ActionIntent intent)
            {
                return intent.ActionType?.Trim().ToLowerInvariant() is
                    "launch_app" or "open_url" or "open_file";
            }

            session = sessionTask is not null
                ? await sessionTask.ConfigureAwait(false)
                : await ConnectLiveSessionAsync(CreateLiveOptions(isVoicePrompt), ct)
                    .ConfigureAwait(false);

            _runLog?.Log(
                "live",
                $"connected target=0x{targetHwnd.ToInt64():X} grounding={groundings.Count}");

            async Task SendStartupAsync()
            {
                framesSent = 0;
                if (initialFrame.PngBytes is { Length: > 0 })
                {
                    await SendLiveFrameAsync(
                            session!,
                            latestAnnotatedBytes,
                            latestAnnotatedMime,
                            ct)
                        .ConfigureAwait(false);
                    framesSent++;
                }

                var shortcuts = await GetShortcutsSafeAsync(
                        initialFrame.ProcessName,
                        groundings,
                        ct)
                    .ConfigureAwait(false);
                var initialWindowTitle = GetCurrentWindowTitle(targetHwnd);
                var appApi = await GetAppApiSafeAsync(
                        initialFrame.ProcessName,
                        groundings,
                        ct,
                        initialWindowTitle)
                    .ConfigureAwait(false);
                if (appApi?.Actions.Count > 0)
                {
                    sentAppApiKeys.Add(
                        FileAppApiCatalog.ResolveAppKey(initialFrame.ProcessName, initialWindowTitle));
                }

                await session!
                    .SendClientTextAsync(
                        BuildLiveContext(
                            goal,
                            initialFrame,
                            groundings,
                            latestTags,
                            BuildOpenWindowsSummary(),
                            shortcuts,
                            taskContext,
                            appApi,
                            initialWindowTitle),
                        true,
                        ct)
                    .ConfigureAwait(false);

                if (initialVoicePcm is { Length: > 0 })
                {
                    const int voiceChunkBytes = 32 * 1024;
                    for (var offset = 0; offset < initialVoicePcm.Length; offset += voiceChunkBytes)
                    {
                        var length = Math.Min(voiceChunkBytes, initialVoicePcm.Length - offset);
                        var chunk = new byte[length];
                        Array.Copy(initialVoicePcm, offset, chunk, 0, length);
                        await session.SendAudioChunkAsync(chunk, ct: ct).ConfigureAwait(false);
                    }

                    await session.SendAudioStreamEndAsync(ct).ConfigureAwait(false);
                    _runLog?.Log("live", $"voice-input sent bytes={initialVoicePcm.Length}");
                }
            }

            async Task<LiveGoalOutcome> FinishFallbackAsync(
                string reason,
                string? goalOverride = null)
            {
                if (session is not null)
                {
                    await CloseAndDisposeLiveSessionAsync(session).ConfigureAwait(false);
                    session = null;
                }

                return FallbackToRest(
                    reason,
                    history,
                    targetHwnd,
                    goalOverride ?? EffectiveVoiceGoal());
            }

            async Task<LiveGoalOutcome> FailTransportAsync(string reason)
            {
                if (session is not null)
                {
                    await CloseAndDisposeLiveSessionAsync(session).ConfigureAwait(false);
                    session = null;
                }

                return FallbackToRest(
                    reason,
                    history,
                    targetHwnd,
                    EffectiveVoiceGoal());
            }

            try
            {
                await SendStartupAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var startupReason = $"{ex.GetType().Name}: {ex.Message}";
                return await FinishFallbackAsync(startupReason).ConfigureAwait(false);
            }

            var consecutiveFailures = 0;
            var nudgeSent = false;
            var zeroActionNudgeSent = false;
            var completionNudged = false;
            var plainTextNudges = 0;
            var judgeRejections = 0;
            var tiebreakerUsed = false;
            var tiebreakerHintSent = false;
            var escalationNote = string.Empty;
            var anyActionAttempted = false;
            var actionsTaken = 0;
            var actionAttempts = 0;
            var lastActionFailed = false;
            var anyActionVerified = false;
            var fileAgentVerified = false;
            var fileAgentOpenedWindow = false;
            // Hard goals get a tighter budget before the Doer takes over.
            var maxConsecutiveFailures = difficulty == TaskDifficulty.Hard
                ? 2
                : MaxLiveConsecutiveFailures;
            var transcript = new StringBuilder();
            var voiceTranscript = new StringBuilder();
            var searchOpenTimes = new List<DateTimeOffset>();
            var recentSiteOpens = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var lastClickTargetId = string.Empty;
            var lastClickHasPixelPoint = false;
            var lastClickPixelX = 0d;
            var lastClickPixelY = 0d;
            var repeatClickCount = 0;
            var lastActionHadMajorScreenChange = false;
            var lastActionStrategyHint = string.Empty;
            var awaitingFreshTurnAfterMutation = false;
            DateTimeOffset? lastMutatingFeedbackUtc = null;
            string? lastOutOfOrderWarning = null;
            var turns = 0;
            var events = 0;
            // Ping-pong (A->B->A->B) guard: track last 4 executed click/key
            // action signatures to detect alternating cycles without progress.
            var recentActionSignatures = new List<string>(4);
            // No-visible-change guard: count consecutive Success+!Verified
            // actions whose error is "No visible change". Reset on verified
            // true or context-switching/wait actions.
            var consecutiveNoVisibleChange = 0;

            void ResetRepeatClick()
            {
                lastClickTargetId = string.Empty;
                lastClickHasPixelPoint = false;
                lastClickPixelX = 0d;
                lastClickPixelY = 0d;
                repeatClickCount = 0;
                recentActionSignatures.Clear();
            }

            bool IsRepeatClickBlocked(ActionIntent intent)
            {
                if (!TryGetLiveClickSignature(
                        intent,
                        latestFrame,
                        groundings,
                        out var targetId,
                        out var hasPixelPoint,
                        out var pixelX,
                        out var pixelY))
                {
                    return false;
                }

                var sameTarget = targetId.Length > 0 &&
                                 string.Equals(
                                     lastClickTargetId,
                                     targetId,
                                     StringComparison.OrdinalIgnoreCase);
                var samePoint = hasPixelPoint && lastClickHasPixelPoint &&
                                ClickDistancePixels(
                                    lastClickPixelX,
                                    lastClickPixelY,
                                    pixelX,
                                    pixelY) <= RepeatClickRadiusPixels;
                var same = (lastClickTargetId.Length > 0 || lastClickHasPixelPoint) &&
                           (sameTarget || samePoint);
                repeatClickCount = same ? repeatClickCount + 1 : 1;
                lastClickTargetId = targetId;
                lastClickHasPixelPoint = hasPixelPoint;
                lastClickPixelX = pixelX;
                lastClickPixelY = pixelY;
                return same && repeatClickCount > MaxConsecutiveIdenticalClicks;
            }

            string GetActionSignature(ActionIntent intent)
            {
                var action = intent.ActionType?.Trim().ToLowerInvariant() ?? string.Empty;
                if (action is "click_element" or "click_coords" or "vision_click")
                {
                    var target = (intent.Target ?? string.Empty).Trim();
                    if (target.Length > 0)
                    {
                        return $"click:{target}";
                    }
                    var parameters = intent.Parameters ?? new Dictionary<string, string>();
                    if (double.TryParse(
                            GetParameter(parameters, "x"),
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out var nx) &&
                        double.TryParse(
                            GetParameter(parameters, "y"),
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out var ny))
                    {
                        return $"click:px:{Math.Floor(nx / 0.15d):0},{Math.Floor(ny / 0.15d):0}";
                    }
                    return "click:unknown";
                }

                if (action == "key_combo")
                {
                    var parameters = intent.Parameters ?? new Dictionary<string, string>();
                    var keys = GetParameter(parameters, "keys") ?? string.Empty;
                    return $"key:{keys}";
                }

                if (action == "type_text")
                {
                    return "type:text";
                }

                if (action == "scroll")
                {
                    return $"scroll:{intent.Target}";
                }

                return $"other:{action}";
            }

            bool IsPingPongBlocked(string signature)
            {
                // Need at least 3 previous signatures to form A->B->A with
                // current=B completing the alternating cycle.
                if (recentActionSignatures.Count < 3)
                {
                    return false;
                }

                var a = recentActionSignatures[^3];
                var b = recentActionSignatures[^2];
                var c = recentActionSignatures[^1];

                return string.Equals(a, c, StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(a, b, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(signature, b, StringComparison.OrdinalIgnoreCase);
            }

            void RecordActionSignature(string signature)
            {
                recentActionSignatures.Add(signature);
                if (recentActionSignatures.Count > 4)
                {
                    recentActionSignatures.RemoveAt(0);
                }
            }

            async Task<(bool Achieved, string? MissingReason)> TryTiebreakerAsync(
                CapturedFrame afterFrame,
                GoalJudgment judgment,
                string? assistantAnswer)
            {
                if (_judgeTiebreaker is null ||
                    tiebreakerUsed ||
                    !(actionsTaken > 0 || !string.IsNullOrWhiteSpace(assistantAnswer)))
                {
                    return (false, null);
                }

                if (taskContext.Checklist.Count > 1 &&
                    taskContext.HasPendingActionSteps() &&
                    (taskContext.FailedOrUnverifiedSteps.Count > 0 || judgment.Probability < 0.15d))
                {
                    _runLog?.Log(
                        "judge",
                        $"phase=live-tiebreaker skipped=true reason=pending-checklist " +
                        $"probability={judgment.Probability:0.###}");
                    return (false, "Unfinished checklist step(s): " + taskContext.FormatActiveProgress());
                }

                tiebreakerUsed = true;
                try
                {
                    var result = await _judgeTiebreaker(
                            goal,
                            afterFrame,
                            history,
                            assistantAnswer,
                            ct)
                        .ConfigureAwait(false);
                    if (result.Achieved)
                    {
                        _runLog?.Log(
                            "judge",
                            $"phase=live-tiebreaker evaluated=true achieved=true " +
                            $"probability={judgment.Probability:0.###}");
                        return (true, null);
                    }

                    var missing = string.IsNullOrWhiteSpace(result.MissingReason)
                        ? null
                        : result.MissingReason!.Trim();
                    _runLog?.Log(
                        "judge",
                        $"phase=live-tiebreaker evaluated=true achieved=false " +
                        $"probability={judgment.Probability:0.###} " +
                        $"missing=\"{Truncate(missing ?? judgment.Reason ?? string.Empty, 160)}\"");
                    return (false, missing);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Missing key, 503, malformed JSON, etc. fall back to the
                    // Decision 2 rejection path exactly as before.
                    _runLog?.LogException("judge", ex, "phase=live-tiebreaker");
                    return (false, null);
                }
            }

            void RememberTiebreakerMissing(string? missing)
            {
                if (string.IsNullOrWhiteSpace(missing))
                {
                    return;
                }

                var trimmed = missing.Trim();
                escalationNote = string.IsNullOrWhiteSpace(escalationNote)
                    ? $"Still missing: {trimmed}"
                    : $"{escalationNote}; Still missing: {trimmed}";
            }

            async Task SendTiebreakerHintAsync(string missing)
            {
                await session!
                    .SendClientTextAsync(
                        $"Not finished yet — still missing: {missing}. Call the needed tool (use focus_window if another open app is needed) now.",
                        true,
                        ct)
                    .ConfigureAwait(false);
            }

            async Task<LiveIntentResult> RunLiveIntentAsync(
                ActionIntent intent,
                bool allowGroundingReuseAfterType = false,
                string? extraMatchContext = null)
            {
                lastActionHadMajorScreenChange = false;
                lastOutOfOrderWarning = null;
                var actionType = intent.ActionType?.Trim() ?? string.Empty;
                var preActionTarget = string.Equals(
                    actionType,
                    "click_element",
                    StringComparison.OrdinalIgnoreCase)
                    ? FindGroundedElementById(groundings, intent.Target)
                    : null;
                (string Name, string StateSummary)? preActionLabel = preActionTarget is null
                    ? null
                    : (preActionTarget.Name ?? string.Empty, GetElementStateSummary(preActionTarget));
                var historyEntryIndex = -1;
                if (actionAttempts >= MaxLiveActions)
                {
                    var limit = StatusNarrator.For(StatusPhase.StepLimit);
                    _runLog?.Log(
                        "result",
                        $"status=live-step-limit actions={actionAttempts} friendly=\"{limit}\"");
                    RaiseStatus(limit);
                    _hudAdapter.SetIdle(limit);
                    return new LiveIntentResult(
                        null,
                        new LiveGoalOutcome(
                            LiveGoalResult.TerminalHandled,
                            history,
                            targetHwnd));
                }

                actionAttempts++;
                anyActionAttempted = true;
                // Only a real executed action starts a fresh step: the
                // plain-text nudge budget must NOT reset for tool events that
                // never execute (invalid tools, rejected done, consult_planner,
                // focus_window, cannot_do), otherwise narration alternating
                // with them stays stuck at nudge=1 until the turn limit.
                plainTextNudges = 0;
                var frameWidthBeforeAction = latestFrame!.Width;
                var frameHeightBeforeAction = latestFrame!.Height;
                var preActionFrame = latestFrame!;
                var preActionHwnd = targetHwnd;
                var outcomeTarget = GetOutcomeTargetOrPixelBucket(intent, preActionFrame);
                lastActionStrategyHint = taskContext.FindStrategyHint(
                    intent.ActionType ?? string.Empty,
                    outcomeTarget) ?? string.Empty;
                var resolvedTargetName = ResolveTargetName(intent, groundings);
                var browserTabSwitchCandidate =
                    IsBrowserTabSwitchCandidate(intent, preActionFrame, groundings);

                // If the app is already open, focus that window instead of
                // spawning a second instance.
                if (string.Equals(
                        intent.ActionType,
                        "launch_app",
                        StringComparison.OrdinalIgnoreCase) &&
                    _windowProvider is IWindowFocuser appFocuser &&
                    FindOpenWindow(
                        GetParameter(
                            intent.Parameters ?? new Dictionary<string, string>(),
                            "app") ?? intent.Target)
                    is { } alreadyOpen)
                {
                    _lastWasShellHotkey = false;
                    appFocuser.EnsureForeground(alreadyOpen.Hwnd);
                    await Task.Delay(WindowSwitchDelay, ct).ConfigureAwait(false);
                    RetargetContextTo(alreadyOpen.Hwnd);

                    groundings = await GroundLiveAsync(latestFrame, targetHwnd).ConfigureAwait(false);
                    var (focusedFrame, focusedHwnd) = CaptureTargetWindow(targetHwnd);
                    var focusedUpdated = false;
                    if (focusedFrame is not null)
                    {
                        latestFrame = focusedFrame;
                        var annotated = await AnnotateLiveAsync(focusedFrame, groundings, focusedHwnd)
                            .ConfigureAwait(false);
                        latestTags = annotated.Tags;
                        latestAnnotatedBytes = annotated.PngBytes;
                        latestAnnotatedMime = annotated.MimeType;
                        focusedUpdated = true;
                    }

                    var focusReceipt = new ExecutionReceipt(
                        intent,
                        ActionStatus.Success,
                        "FocusExisting",
                        null,
                        Verified: true);
                    taskContext.RecordOutcome(new TaskActionOutcome(
                        intent.ActionType ?? string.Empty,
                        outcomeTarget,
                        Changed: focusedUpdated,
                        Verified: true,
                        StateHash: HashCode.Combine(groundings.Count, GetCurrentWindowTitle(targetHwnd))));
                    lastOutOfOrderWarning = UpdateChecklistAfterAction(
                        intent,
                        focusReceipt,
                        alreadyOpen.Title,
                        latestFrame,
                        targetHwnd,
                        extraMatchContext);
                    RecordReceipt(focusReceipt);
                    consecutiveFailures = 0;
                    history.Add(
                        $"{intent.ActionType} {intent.Target} " +
                        $"(focused existing {alreadyOpen.ProcessName})");
                    actionsTaken++;
                    lastActionFailed = false;
                    anyActionVerified = true;
                    _runLog?.Log(
                        "window",
                        $"focus-existing app={intent.Target} " +
                        $"window=0x{alreadyOpen.Hwnd.ToInt64():X}");
                    return new LiveIntentResult(focusReceipt, null, focusedUpdated);
                }

                var receipt = await ProcessIntentAsync(
                        intent,
                        latestFrame,
                        targetHwnd,
                        groundings,
                        ct,
                        goal,
                        onStageTiming: (stage, elapsedMs) =>
                        {
                            switch (stage)
                            {
                                case "execute":
                                    executeMs = elapsedMs;
                                    break;
                                case "settle":
                                    settleMs = elapsedMs;
                                    break;
                                case "verify":
                                    verifyMs = elapsedMs;
                                    break;
                            }
                        })
                    .ConfigureAwait(false);
                if (receipt is null)
                {
                    var transient = StatusNarrator.For(StatusPhase.TransientFailure);
                    _runLog?.Log("result", "status=transient-failure");
                    RaiseStatus(transient);
                    _hudAdapter.SetIdle(transient);
                    return new LiveIntentResult(
                        null,
                        new LiveGoalOutcome(
                            LiveGoalResult.TerminalHandled,
                            history,
                            targetHwnd));
                }

                RecordReceipt(receipt);
                if (receipt.Blocked)
                {
                    var blocked = StatusNarrator.For(StatusPhase.Blocked);
                    _runLog?.Log("result", "status=live-blocked");
                    RaiseStatus(blocked);
                    _hudAdapter.SetIdle(blocked);
                    return new LiveIntentResult(
                        receipt,
                        new LiveGoalOutcome(
                            LiveGoalResult.TerminalHandled,
                            history,
                            targetHwnd));
                }

                if (IsCancellation(receipt))
                {
                    var stopped = StatusNarrator.For(StatusPhase.Stopped);
                    _runLog?.Log("result", "status=live-stopped");
                    RaiseStatus(stopped);
                    _hudAdapter.SetIdle(stopped);
                    return new LiveIntentResult(
                        receipt,
                        new LiveGoalOutcome(
                            LiveGoalResult.TerminalHandled,
                            history,
                            targetHwnd));
                }

                if (receipt.Status == ActionStatus.Success)
                {
                    consecutiveFailures = 0;
                    history.Add(DescribeHistoryEntry(intent, receipt, latestFrame, groundings));
                    historyEntryIndex = history.Count - 1;
                    actionsTaken++;
                    lastActionFailed = false;
                    if (receipt.Verified)
                    {
                        anyActionVerified = true;
                        consecutiveNoVisibleChange = 0;
                    }
                    else if (receipt.Error is { } err &&
                             err.Contains("No visible change", StringComparison.OrdinalIgnoreCase))
                    {
                        consecutiveNoVisibleChange++;
                    }
                    else
                    {
                        consecutiveNoVisibleChange = 0;
                    }

                    if (IsSystemPower(intent))
                    {
                        _hudAdapter.ShowResult("Done.");
                        _runLog?.Log("result", "status=live-done reason=system-power");
                        var powerDone = StatusNarrator.For(StatusPhase.Success);
                        RaiseStatus(powerDone);
                        _hudAdapter.SetIdle(powerDone);
                        return new LiveIntentResult(
                            receipt,
                            new LiveGoalOutcome(
                                LiveGoalResult.Completed,
                                history,
                                targetHwnd));
                    }

                    var closeLabel = ResolveTargetName(intent, groundings);
                    var closeIntent =
                        IsCloseWindowIntent(intent, closeLabel, policy: null) ||
                        IsTopRightCloseClick(intent, latestFrame) ||
                        string.Equals(receipt.Error, TargetWindowClosedMessage, StringComparison.Ordinal);
                    if (closeIntent &&
                        GoalRequestsWindowClose(goal) &&
                        IsTargetWindowGone(targetHwnd) &&
                        (!HasOtherUsableWindow(targetHwnd) || !IsMultiStepGoal(goal, difficulty)))
                    {
                        _hudAdapter.ShowResult("Done.");
                        _runLog?.Log("result", "status=live-done reason=window-closed");
                        var closedDone = StatusNarrator.For(StatusPhase.Success);
                        RaiseStatus(closedDone);
                        _hudAdapter.SetIdle(closedDone);
                        return new LiveIntentResult(
                            receipt,
                            new LiveGoalOutcome(
                                LiveGoalResult.Completed,
                                history,
                                targetHwnd));
                    }
                }
                else
                {
                    // Deterministic pixel/UIA verification is advisory for Live:
                    // only hard execution failures count, and the Live model
                    // gets the fresh frame to judge visually.
                    lastActionFailed = true;
                    consecutiveFailures++;
                    if (consecutiveFailures >= maxConsecutiveFailures)
                    {
                        return new LiveIntentResult(
                            receipt,
                            EscalateToDoer("consecutive-failures"));
                    }
                }

                if (MaySwitchTargetWindow(intent) && receipt.Status == ActionStatus.Success)
                {
                    var (retargetedFrame, newHwnd) = CaptureTargetWindow(IntPtr.Zero);
                    if (newHwnd != IntPtr.Zero &&
                        IsUsableTargetFrame(retargetedFrame) &&
                        (AlwaysRetargetsAfterAction(intent) || newHwnd != targetHwnd))
                    {
                        _runLog?.Log(
                            "window",
                            $"retarget action={intent.ActionType} " +
                            $"from=0x{targetHwnd.ToInt64():X} to=0x{newHwnd.ToInt64():X}");
                        if (IsExplicitContextSwitch(intent))
                        {
                            consecutiveNoVisibleChange = 0;
                            RetargetContextTo(newHwnd);
                        }
                        else
                        {
                            RetargetTo(newHwnd);
                        }
                        if (retargetedFrame is not null)
                        {
                            latestFrame = retargetedFrame;
                        }
                    }
                }

                var frameUpdated = false;
                var (after, afterHwnd) = CaptureTargetWindow(targetHwnd);
                var stayedOnSameWindow = afterHwnd != IntPtr.Zero && afterHwnd == preActionHwnd;
                if (IsExplicitContextSwitch(intent))
                {
                    consecutiveNoVisibleChange = 0;
                    RetargetContextTo(afterHwnd);
                }
                else
                {
                    RetargetTo(afterHwnd);
                }

                if (browserTabSwitchCandidate &&
                    stayedOnSameWindow &&
                    after is not null &&
                    preActionFrame.PngBytes is { Length: >= MinUsableTargetCaptureBytes } previousTabBytes &&
                    after.PngBytes is { } afterBytes &&
                    SettleVerificationService.ComputeDifferenceRatio(previousTabBytes, afterBytes) >
                        TabSwitchChangeThreshold)
                {
                    RememberBrowserTabMilestone(preActionFrame);
                }

                var screenChangeRatio = after is not null &&
                                        preActionFrame.PngBytes is { Length: > 0 } beforeBytes &&
                                        after.PngBytes is { Length: > 0 } afterBytesForDiff
                    ? SettleVerificationService.ComputeDifferenceRatio(beforeBytes, afterBytesForDiff)
                    : 0d;
                lastActionHadMajorScreenChange = screenChangeRatio >= 0.5d;
                taskContext.RecordOutcome(new TaskActionOutcome(
                    intent.ActionType ?? string.Empty,
                    outcomeTarget,
                    Changed: screenChangeRatio > 0d,
                    Verified: receipt.Verified,
                    StateHash: HashCode.Combine(groundings.Count, GetCurrentWindowTitle(afterHwnd))));
                lastOutOfOrderWarning = UpdateChecklistAfterAction(
                    intent,
                    receipt,
                    resolvedTargetName,
                    after,
                    afterHwnd,
                    extraMatchContext);

                var isPureType = allowGroundingReuseAfterType &&
                                 receipt.Status == ActionStatus.Success &&
                                 receipt.Verified &&
                                 receipt.Error is null &&
                                 intent.ActionType?.Trim() is { } typeAction &&
                                 (string.Equals(typeAction, "type_text", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(typeAction, "type_at_coords", StringComparison.OrdinalIgnoreCase));
                var canReuseGrounding = isPureType &&
                                        !lastActionHadMajorScreenChange &&
                                        stayedOnSameWindow &&
                                        after is not null;
                if (canReuseGrounding)
                {
                    _runLog?.Log(
                        "ground",
                        $"live-after-action reused=true elements={groundings.Count} screenDiff={screenChangeRatio:P0}");
                }
                else
                {
                    groundings = await GroundLiveAsync(after ?? latestFrame, afterHwnd).ConfigureAwait(false);
                    _runLog?.Log("ground", $"live-after-action elements={groundings?.Count ?? 0}");
                }

                string? targetLabelTransition = null;
                if (preActionLabel is { } beforeLabel && stayedOnSameWindow)
                {
                    var sameElement = FindGroundedElementById(groundings, intent.Target);
                    if (sameElement is not null)
                    {
                        var afterLabel = (
                            Name: sameElement.Name ?? string.Empty,
                            StateSummary: GetElementStateSummary(sameElement));
                        if (!string.Equals(beforeLabel.Name, afterLabel.Name, StringComparison.Ordinal) ||
                            !string.Equals(beforeLabel.StateSummary, afterLabel.StateSummary, StringComparison.Ordinal))
                        {
                            targetLabelTransition =
                                $"({FormatTargetLabel(beforeLabel.Name, beforeLabel.StateSummary)} -> " +
                                $"{FormatTargetLabel(afterLabel.Name, afterLabel.StateSummary)})";
                        }
                    }
                }
                if (historyEntryIndex >= 0 && !string.IsNullOrWhiteSpace(targetLabelTransition))
                {
                    history[historyEntryIndex] = $"{history[historyEntryIndex]} {targetLabelTransition}";
                }

                if (after is not null)
                {
                    latestFrame = after;
                    var annotated = await AnnotateLiveAsync(after, groundings, afterHwnd)
                        .ConfigureAwait(false);
                    latestTags = annotated.Tags;
                    latestAnnotatedBytes = annotated.PngBytes;
                    latestAnnotatedMime = annotated.MimeType;
                    frameUpdated = true;
                }

                // A fullscreen toggle that resized the window must be visually
                // checked before the model is allowed to press another toggle
                // (F11 -> Escape -> F11 thrash).
                var windowResized =
                    (frameWidthBeforeAction > 0 &&
                     frameHeightBeforeAction > 0 &&
                     (latestFrame!.Width != frameWidthBeforeAction ||
                      latestFrame.Height != frameHeightBeforeAction)) ||
                    FrameLooksResized(receipt.Error);
                if (_judge is not null &&
                    windowResized &&
                    IsFullscreenToggleIntent(intent) &&
                    MentionsFullscreen(goal))
                {
                    GoalJudgment toggleJudgment;
                    try
                    {
                        var (toggleFrame, toggleHwnd) = CaptureTargetWindow(targetHwnd);
                        RetargetTo(toggleHwnd);
                        toggleJudgment = await _judge
                            .VerifyGoalAsync(
                                goal,
                                latestFrame,
                                toggleFrame ?? latestFrame,
                                history,
                                milestoneFrames,
                                ct)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _runLog?.LogException("judge", ex, "phase=live-fullscreen-toggle");
                        toggleJudgment = new GoalJudgment(
                            false,
                            0d,
                            0d,
                            ex.Message,
                            WasEvaluated: false);
                    }

                    _runLog?.Log(
                        "judge",
                        $"phase=live-fullscreen-toggle evaluated={toggleJudgment.WasEvaluated} " +
                        $"achieved={toggleJudgment.Achieved} " +
                        $"probability={toggleJudgment.Probability:0.###}");

                    if (toggleJudgment.WasEvaluated && toggleJudgment.Achieved)
                    {
                        _hudAdapter.ShowResult("Done.");
                        _runLog?.Log("result", "status=live-done");
                        var toggleDone = StatusNarrator.For(StatusPhase.Success);
                        RaiseStatus(toggleDone);
                        _hudAdapter.SetIdle(toggleDone);
                        return new LiveIntentResult(
                            receipt,
                            new LiveGoalOutcome(
                                LiveGoalResult.Completed,
                                history,
                                targetHwnd));
                    }

                    await session!
                        .SendClientTextAsync(
                            "The fullscreen toggle changed the window size but the goal is not confirmed yet. Inspect the fresh screenshot BEFORE pressing another toggle (F11, Escape, or a titlebar click) - do NOT rapidly alternate toggles.",
                            true,
                            ct)
                        .ConfigureAwait(false);
                }

                LogTiming();
                return new LiveIntentResult(receipt, null, frameUpdated);
            }

            object BuildActionResponse(ExecutionReceipt receipt, string? appApiLine = null)
            {
                var tagTable = BuildLiveTagTable(
                    latestTags,
                    latestFrame,
                    latestNewlyAppearedKeys);
                var actionType = receipt.Intent.ActionType?.Trim() ?? string.Empty;
                var previousWasClickCoords = lastActionWasClickCoords;
                var note = lastActionHadMajorScreenChange
                    ? "Screen changed significantly — inspect the new state before clicking the same spot again."
                    : "Step recorded; use the fresh screenshot and tags to take the next unfinished step, never repeat a worked action, and call done only when the whole goal is finished.";
                if (consecutiveNoVisibleChange >= 3)
                {
                    note = "Three actions in a row produced no visible screen change — check if a blocking modal popup/menu needs OK or Esc, or use find_ui / Ctrl+F / focus_window to reach the target.";
                }
                var response = new Dictionary<string, object?>
                {
                    ["status"] = receipt.Status.ToString(),
                    ["executed"] = receipt.Status == ActionStatus.Success,
                    ["deterministicVerified"] = receipt.Verified,
                    ["tags"] = tagTable,
                    ["openWindows"] = BuildOpenWindowsSummary(),
                    ["completedSteps"] = history.TakeLast(10).ToArray(),
                    ["note"] = note
                };
                if (IsFocusedControlEchoAction(actionType) &&
                    TryReadFocusedControl(out var focusedName, out var focusedType, out var focusedLabel))
                {
                    response["focusedControl"] = focusedLabel;
                    if (string.Equals(actionType, "type_text", StringComparison.OrdinalIgnoreCase) &&
                        (GetParameter(receipt.Intent.Parameters ?? new Dictionary<string, string>(), "text")?.Length ?? 0) > 40 &&
                        (!HasExplicitGroundedTarget(receipt.Intent, groundings) || previousWasClickCoords) &&
                        (ContainsSearchHint(focusedName) || ContainsSearchHint(focusedType)))
                    {
                        var displayName = string.IsNullOrWhiteSpace(focusedName)
                            ? "the focused control"
                            : $"'{focusedName}'";
                        note += $" Warning: text landed in a Search/Find box ({displayName}) — verify this is the intended field, not a document or message editor.";
                        response["note"] = note;
                    }
                }

                lastActionWasClickCoords = string.Equals(
                    actionType,
                    "click_coords",
                    StringComparison.OrdinalIgnoreCase);
                if (taskContext.Checklist.Count > 1)
                {
                    response["goalSteps"] = taskContext.FormatChecklist();
                    response["progressChecklist"] = taskContext.FormatActiveProgress();
                }

                if (!string.IsNullOrWhiteSpace(lastActionStrategyHint))
                {
                    response["strategyHint"] = lastActionStrategyHint;
                }

                if (string.Equals(actionType, "type_text", StringComparison.OrdinalIgnoreCase) &&
                    !receipt.Verified)
                {
                    response["note"] = "Typing was not verified. Inspect the field and correct any missing text before submitting or finishing.";
                    if (!string.IsNullOrWhiteSpace(receipt.Error))
                    {
                        response["verificationError"] = receipt.Error;
                    }
                }

                if (lastActionWindowPinChanged)
                {
                    response["windowPinNote"] = "The previous target window is no longer available; continuing in the newly active window.";
                }

                if (workingNotes.Count > 0)
                {
                    response["workingNotes"] = workingNotes.ToArray();
                }

                if (!string.IsNullOrWhiteSpace(appApiLine))
                {
                    response["appApi"] = appApiLine;
                }

                if (!string.IsNullOrWhiteSpace(lastOutOfOrderWarning))
                {
                    var currentNote = response.TryGetValue("note", out var noteValue)
                        ? noteValue as string ?? string.Empty
                        : string.Empty;
                    response["note"] = string.IsNullOrWhiteSpace(currentNote)
                        ? lastOutOfOrderWarning
                        : currentNote + " " + lastOutOfOrderWarning;
                    lastOutOfOrderWarning = null;
                }

                return response;
            }

            async Task SendActionFeedbackAsync(
                LiveToolCall call,
                ExecutionReceipt receipt,
                bool frameUpdated)
            {
                if (typeOnlyGoal &&
                    string.Equals(
                        receipt.Intent.ActionType?.Trim(),
                        "type_text",
                        StringComparison.OrdinalIgnoreCase) &&
                    receipt.Verified)
                {
                    typeOnlyGoalSatisfied = true;
                }

                string? appApiLine = null;
                if (_appApiCatalog is not null &&
                    latestFrame is { ProcessName.Length: > 0 })
                {
                    var currentTitle = GetCurrentWindowTitle(targetHwnd);
                    var resolvedKey = FileAppApiCatalog.ResolveAppKey(
                        latestFrame.ProcessName,
                        currentTitle);
                    if (resolvedKey.Length > 0 && !sentAppApiKeys.Contains(resolvedKey))
                    {
                        var liveAppApi = await GetAppApiSafeAsync(
                                latestFrame.ProcessName,
                                groundings,
                                ct,
                                currentTitle)
                            .ConfigureAwait(false);
                        appApiLine = FormatAppApiLine(
                            latestFrame.ProcessName,
                            liveAppApi,
                            currentTitle);
                        if (!string.IsNullOrWhiteSpace(appApiLine))
                        {
                            sentAppApiKeys.Add(resolvedKey);
                        }
                    }
                }

                await session!
                    .SendToolResponsesAsync(
                        [new LiveToolResult(call.Id, call.Name, BuildActionResponse(receipt, appApiLine))],
                        ct)
                    .ConfigureAwait(false);

                if ((frameUpdated || pendingDriftFrame) &&
                    latestAnnotatedBytes is { Length: > 0 } &&
                    framesSent < MaxLiveFrames)
                {
                    pendingDriftFrame = false;
                    await SendLiveFrameAsync(
                            session!,
                            latestAnnotatedBytes,
                            latestAnnotatedMime,
                            ct)
                        .ConfigureAwait(false);
                    framesSent++;
                }
            }

            LiveGoalOutcome EscalateToDoer(string reason)
            {
                _runLog?.Log("live", $"escalate=doer reason={reason}");
                var goalOverride = EffectiveVoiceGoal();
                if (!string.IsNullOrWhiteSpace(escalationNote))
                {
                    var goalWithNote = $"{goalOverride ?? goal}\n{escalationNote}";
                    goalOverride = goalWithNote;
                    history.Add(escalationNote);
                }

                return new LiveGoalOutcome(
                    LiveGoalResult.FallbackToRest,
                    history,
                    targetHwnd,
                    goalOverride);
            }

            LiveGoalOutcome FinishLiveFailure(string logStatus, string reason)
            {
                _runLog?.Log("result", $"{logStatus} kind=escalate");
                return EscalateToDoer(reason);
            }

            LiveGoalOutcome CompleteFromSpeech()
            {
                var message = transcript.ToString().Trim();
                if (string.IsNullOrWhiteSpace(message))
                {
                    message = "Done.";
                }

                _hudAdapter.ShowResult(message);
                _runLog?.Log("result", "status=live-speech-completed");
                var done = StatusNarrator.For(StatusPhase.Success);
                RaiseStatus(done);
                _hudAdapter.SetIdle(done);
                return new LiveGoalOutcome(
                    LiveGoalResult.Completed,
                    history,
                    targetHwnd);
            }

            async Task<bool> RefreshSpeechJudgeFrameAsync()
            {
                groundings = await GroundLiveAsync(latestFrame, targetHwnd).ConfigureAwait(false);
                var (freshFrame, freshHwnd) = CaptureTargetWindow(targetHwnd);
                RetargetTo(freshHwnd);
                if (freshFrame is not null)
                {
                    latestFrame = freshFrame;
                    var annotated = await AnnotateLiveAsync(freshFrame, groundings, freshHwnd)
                        .ConfigureAwait(false);
                    latestTags = annotated.Tags;
                    latestAnnotatedBytes = annotated.PngBytes;
                    latestAnnotatedMime = annotated.MimeType;
                }

                if (latestAnnotatedBytes is { Length: > 0 } &&
                    framesSent < MaxLiveFrames)
                {
                    await SendLiveFrameAsync(
                            session!,
                            latestAnnotatedBytes,
                            latestAnnotatedMime,
                            ct)
                        .ConfigureAwait(false);
                    framesSent++;
                    return true;
                }

                return false;
            }

            var lastTurnProgressUtc = _utcNow();
            while (turns < MaxLiveTurns && events < MaxLiveEvents)
            {
                events++;
                try
                {
                    using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    turnCts.CancelAfter(LiveTurnTimeout);

                    LiveServerEvent? evt;
                    var turnWatch = Stopwatch.StartNew();
                    try
                    {
                        evt = await session.ReceiveEventAsync(turnCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        return await FailTransportAsync("timeout").ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        return await FailTransportAsync($"{ex.GetType().Name}: {ex.Message}")
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        turnWatch.Stop();
                        turnMs += turnWatch.Elapsed.TotalMilliseconds;
                    }

                    if (evt is null)
                    {
                        return await FailTransportAsync("socket closed").ConfigureAwait(false);
                    }

                    switch (evt)
                {
                    case LiveServerContentEvent content:
                    {
                        if (!string.IsNullOrEmpty(content.InputTranscript))
                        {
                            voiceTranscript.Append(content.InputTranscript);
                            var spoken = voiceTranscript.ToString().Trim();
                            goal = string.IsNullOrWhiteSpace(spoken) ? "Voice command" : spoken;
                            _runLog?.Log(
                                "live",
                                $"voice-transcript=\"{Truncate(goal, 200)}\"");
                        }

                        if (ShouldSpeakReply(isVoicePrompt) &&
                            content.AudioPcmBytes is { Length: > 0 } replyPcm)
                        {
                            _audioPlayer?.EnqueuePcm24k(replyPcm);
                        }

                        AppendLiveText(transcript, content);
                        if (!content.TurnComplete)
                        {
                            // Streaming audio/transcript chunks are partial
                            // pieces of the current turn and must not consume
                            // the model-turn budget. If chunks keep arriving
                            // without any tool call or TurnComplete for longer
                            // than the turn-stall watchdog, hand off to REST.
                            var stalledFor = _utcNow() - lastTurnProgressUtc;
                            if (stalledFor >= _turnStallTimeout)
                            {
                                _runLog?.Log(
                                    "live",
                                    $"turn stall watchdog elapsed={(int)stalledFor.TotalSeconds}s " +
                                    $"timeout={(int)_turnStallTimeout.TotalSeconds}s");
                                return await FinishFallbackAsync("turn stall watchdog")
                                    .ConfigureAwait(false);
                            }

                            break;
                        }

                        // Empty trailing TurnComplete frames after a tool call
                        // (text="" after grounding) are not narration: never
                        // nudge, count a nudge or spend a turn on them.
                        var canClearOnTurnComplete =
                            !string.IsNullOrWhiteSpace(transcript.ToString()) ||
                            _minTurnLatencyForStreamedGuard <= TimeSpan.Zero ||
                            lastMutatingFeedbackUtc is not { } fbForTurn ||
                            (_utcNow() - fbForTurn) >= _minTurnLatencyForStreamedGuard;
                        if (canClearOnTurnComplete)
                        {
                            awaitingFreshTurnAfterMutation = false;
                        }

                        if (anyActionAttempted && string.IsNullOrWhiteSpace(transcript.ToString()))
                        {
                            transcript.Clear();
                            break;
                        }

                        lastTurnProgressUtc = _utcNow();
                        turns++;
                        if (anyActionAttempted)
                        {
                            // Decision 2 is asked FIRST when a plain-text turn
                            // completes after actions: a visually confirmed goal
                            // completes immediately with zero nudges. Only an
                            // evaluated "not achieved" verdict is nudged, with
                            // judge feedback and a fresh annotated frame.
                            // Mid-task narration ("now let me open Word") skips
                            // the Judge entirely: it is not a completion claim.
                            var turnText = transcript.ToString();
                            var judgeDue = LooksLikeCompletionSpeech(turnText) ||
                                           plainTextNudges >= 2;
                            GoalJudgment? judgment = null;
                            if (_judge is not null && judgeDue)
                            {
                                // Empty desktop + pure greeting/question +
                                // no actions taken: complete cleanly without
                                // sending a 0-byte image to the Judge.
                                if (actionsTaken == 0 &&
                                    latestFrame.PngBytes.Length == 0 &&
                                    IsPureGreetingOrQuestion(goal))
                                {
                                    _runLog?.Log(
                                        "result",
                                        $"status=live-speech-completed reason=empty-desktop-pure-question actions=0 goal=\"{Truncate(goal, 120)}\"");
                                    return CompleteFromSpeech();
                                }

                                try
                                {
                                    judgment = await _judge
                                        .VerifyGoalAsync(
                                            goal,
                                            captured,
                                            latestFrame,
                                            history,
                                            milestoneFrames,
                                            ct,
                                            turnText)
                                        .ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    _runLog?.LogException(
                                        "judge",
                                        ex,
                                        "phase=live-speech-verify-goal");
                                    judgment = new GoalJudgment(
                                        false,
                                        0d,
                                        0d,
                                        ex.Message,
                                        WasEvaluated: false);
                                }
                            }
                            else if (_judge is not null)
                            {
                                plainTextNudges++;
                                _runLog?.Log(
                                    "live",
                                    $"plain-text narration judge=skipped nudge={plainTextNudges} " +
                                    $"text=\"{Truncate(turnText.Trim(), 80)}\"");
                                await session
                                    .SendClientTextAsync(
                                        "If any part of the user's goal is still unfinished, call the next tool; otherwise call done(summary) with what you completed.",
                                        true,
                                        ct)
                                    .ConfigureAwait(false);
                                transcript.Clear();
                                break;
                            }

                            if (judgment is { WasEvaluated: true })
                            {
                                var speechAchieved = judgment.Achieved ||
                                    (anyActionVerified && judgment.Probability >= 0.45);
                                if (speechAchieved)
                                {
                                    _runLog?.Log(
                                        "judge",
                                        $"phase=live-speech-verify-goal evaluated=true achieved=true " +
                                        $"probability={judgment.Probability:0.###}");
                                    return CompleteFromSpeech();
                                }

                                var speechTiebreak = await TryTiebreakerAsync(
                                        latestFrame,
                                        judgment,
                                        turnText)
                                    .ConfigureAwait(false);
                                if (speechTiebreak.Achieved)
                                {
                                    _runLog?.Log(
                                        "judge",
                                        $"phase=live-speech-verify-goal evaluated=true achieved=false " +
                                        $"probability={judgment.Probability:0.###} tiebreaker=override");
                                    return CompleteFromSpeech();
                                }

                                var speechMissingRaw = speechTiebreak.MissingReason?.Trim();
                                var speechMissing = string.IsNullOrWhiteSpace(speechMissingRaw)
                                    ? string.Empty
                                    : $" Tiebreaker missing: {speechMissingRaw}.";
                                var tiebreakerHintDue =
                                    !string.IsNullOrWhiteSpace(speechMissingRaw) &&
                                    !tiebreakerHintSent;
                                RememberTiebreakerMissing(speechMissingRaw);
                                if (tiebreakerHintDue)
                                {
                                    tiebreakerHintSent = true;
                                }

                                plainTextNudges++;
                                _runLog?.Log(
                                    "judge",
                                    $"phase=live-speech-verify-goal evaluated=true achieved=false " +
                                    $"probability={judgment.Probability:0.###} nudges={plainTextNudges}");
                                if (plainTextNudges > MaxLivePlainTextNudges && !tiebreakerHintDue)
                                {
                                    _runLog?.Log(
                                        "live",
                                        $"plain-text turn after action nudge-limit={MaxLivePlainTextNudges}");
                                    return EscalateToDoer("judge-rejected-speech");
                                }

                                _runLog?.Log(
                                    "live",
                                    $"plain-text turn after action nudge={plainTextNudges}");
                                if (tiebreakerHintDue)
                                {
                                    await SendTiebreakerHintAsync(speechMissingRaw!)
                                        .ConfigureAwait(false);
                                }
                                else
                                {
                                    await session
                                        .SendClientTextAsync(
                                            $"The visual Judge checked the screen and the goal is not yet achieved (probability: {judgment.Probability:0.##})." +
                                            speechMissing + " " +
                                            (plainTextNudges >= 2
                                                ? "Check the updated tags and finish the remaining step(s) or call cannot_do(reason)."
                                                : "Inspect the latest screenshot and message thread: complete any missing step, wait or re-check if a reply was just submitted, or call done(summary) with the full answer."),
                                            true,
                                            ct)
                                        .ConfigureAwait(false);
                                }
                                await RefreshSpeechJudgeFrameAsync().ConfigureAwait(false);
                            }
                            else
                            {
                                if (anyActionVerified && !lastActionFailed)
                                {
                                    _runLog?.Log(
                                        "judge",
                                        "phase=live-speech-verify-goal evaluated=false " +
                                        "reason=judge-unavailable action-verified=true");
                                    return CompleteFromSpeech();
                                }

                                if (!completionNudged)
                                {
                                    completionNudged = true;
                                    await session
                                        .SendClientTextAsync(
                                            LivePlainTextNudge +
                                            " Do not claim success: the action did not succeed or could not be verified. Take another action and inspect the fresh screenshot, or call cannot_do(reason) if it is impossible.",
                                            true,
                                            ct)
                                        .ConfigureAwait(false);
                                }
                                else
                                {
                                    return FinishLiveFailure("status=live-failed", "done-unverified");
                                }
                            }
                        }
                        else if (!nudgeSent && actionsTaken == 0)
                        {
                            nudgeSent = true;
                            await session.SendClientTextAsync(
                                    "Please take the next action or call done.",
                                    true,
                                    ct)
                                .ConfigureAwait(false);
                        }
                        else if (actionsTaken == 0 && nudgeSent)
                        {
                            var message = transcript.ToString().Trim();
                            if (IsPureGreetingOrQuestion(goal))
                            {
                                if (!string.IsNullOrWhiteSpace(message))
                                {
                                    _hudAdapter.ShowResult(message);
                                }

                                _runLog?.Log(
                                    "result",
                                    "status=live-completed reason=pure-answer actions=0");
                                var pureAnswerDone = StatusNarrator.For(StatusPhase.Success);
                                RaiseStatus(pureAnswerDone);
                                _hudAdapter.SetIdle(pureAnswerDone);
                                return new LiveGoalOutcome(
                                    LiveGoalResult.Completed,
                                    history,
                                    targetHwnd);
                            }

                            if (IsExplicitNoActionExplanation(message))
                            {
                                _hudAdapter.ShowResult(message);
                                _runLog?.Log(
                                    "result",
                                    "status=live-completed reason=explicit-explanation actions=0");
                                var explanationDone = StatusNarrator.For(StatusPhase.Success);
                                RaiseStatus(explanationDone);
                                _hudAdapter.SetIdle(explanationDone);
                                return new LiveGoalOutcome(
                                    LiveGoalResult.Completed,
                                    history,
                                    targetHwnd);
                            }

                            if (!zeroActionNudgeSent)
                            {
                                zeroActionNudgeSent = true;
                                _runLog?.Log(
                                    "live",
                                    "zero-action completion nudge=1 reason=actionable-goal-unstarted");
                                await session.SendClientTextAsync(
                                        "No action was executed yet. Inspect the screen, call find_ui, or scroll to start the task — only call done when finished, or explain via cannot_do if impossible.",
                                        true,
                                        ct)
                                    .ConfigureAwait(false);
                                transcript.Clear();
                                break;
                            }

                            return FinishLiveFailure("status=live-failed", "zero-action-unresolved");
                        }
                        else
                        {
                            return FinishLiveFailure("status=live-failed", "plain-text");
                        }

                        transcript.Clear();
                        break;
                    }

                    case LiveToolCallEvent toolCalls:
                    {
                        var liveToolCallNow = _utcNow();
                        lastTurnProgressUtc = liveToolCallNow;
                        if (awaitingFreshTurnAfterMutation &&
                            (_minTurnLatencyForStreamedGuard <= TimeSpan.Zero ||
                             (lastMutatingFeedbackUtc is { } feedbackForClear &&
                              (liveToolCallNow - feedbackForClear) >= _minTurnLatencyForStreamedGuard)))
                        {
                            awaitingFreshTurnAfterMutation = false;
                        }

                        turns++;
                        transcript.Clear();
                        var mutatingActionExecuted = false;
                        foreach (var call in toolCalls.Calls)
                        {
                            var action = SplashDownLiveTools.MapToolCall(call);
                            if (awaitingFreshTurnAfterMutation &&
                                _minTurnLatencyForStreamedGuard > TimeSpan.Zero &&
                                (action.Kind is LiveToolActionKind.ExecuteIntent or
                                    LiveToolActionKind.AppAction or
                                    LiveToolActionKind.AppAgent or
                                    LiveToolActionKind.FocusWindow or
                                    LiveToolActionKind.ClickTag or
                                    LiveToolActionKind.HoverTag or
                                    LiveToolActionKind.TypeIntoTag or
                                    LiveToolActionKind.TypeAtCoords))
                            {
                                var elapsedMs = lastMutatingFeedbackUtc is { } feedbackForSkip
                                    ? (int)(liveToolCallNow - feedbackForSkip).TotalMilliseconds
                                    : 0;
                                _runLog?.Log(
                                    "guard",
                                    $"live-streamed-batch-stopped elapsedMs={elapsedMs} skipped={call.Name}");
                                await session.SendToolResponsesAsync(
                                    [new LiveToolResult(call.Id, call.Name, new
                                    {
                                        ok = false,
                                        skipped = true,
                                        note = "Paused streamed batch after screen-changing action — inspect the fresh screenshot and updatedTags before taking the next step."
                                    })],
                                    ct).ConfigureAwait(false);
                                continue;
                            }

                            if (typeOnlyGoal && action.PressEnter)
                            {
                                _runLog?.Log(
                                    "guard",
                                    $"type-only-submit blocked action={call.Name} reason=implicit-enter");
                                action = action with { PressEnter = false };
                            }

                            if (typeOnlyGoalSatisfied &&
                                action.Kind is not (LiveToolActionKind.Done or LiveToolActionKind.CannotDo))
                            {
                                _runLog?.Log(
                                    "guard",
                                    $"type-only-scope blocked action={call.Name} reason=text-already-entered");
                                await session.SendToolResponsesAsync(
                                    [new LiveToolResult(
                                        call.Id,
                                        call.Name,
                                        new
                                        {
                                            ok = false,
                                            outOfScope = true,
                                            error = "The requested text is already entered and verified. Do not submit, open tabs, or navigate; call done(summary) now unless the user explicitly asked to send or submit it."
                                        })],
                                    ct).ConfigureAwait(false);
                                break;
                            }

                            var typeOnlyScopeExit = typeOnlyGoal
                                ? GetTypeOnlyScopeExitReason(action, groundings, latestTags)
                                : null;
                            if (typeOnlyScopeExit is not null)
                            {
                                _runLog?.Log(
                                    "guard",
                                    $"type-only-submit blocked action={call.Name} reason={typeOnlyScopeExit}");
                                await session.SendToolResponsesAsync(
                                    [new LiveToolResult(
                                        call.Id,
                                        call.Name,
                                        new
                                        {
                                            ok = false,
                                            outOfScope = true,
                                            error = "The user asked only to type text. Leave the text in the field without pressing Enter or clicking a Send/Submit/New Tab/Close control."
                                        })],
                                    ct).ConfigureAwait(false);
                                break;
                            }

                            lastActionWindowPinChanged = false;
                            lastActionStrategyHint = string.Empty;
                            pendingDriftFrame = false;
                            var tagsSeenByLive = latestTags;
                            var hwndSeenByLive = targetHwnd;
                            var explicitlySwitchesContext = action.Kind == LiveToolActionKind.FocusWindow ||
                                action.Intent?.ActionType?.Trim().ToLowerInvariant() is
                                    "launch_app" or "open_url" or "open_file";
                            if (!explicitlySwitchesContext)
                            {
                                await CheckUnexpectedWindowDriftAsync().ConfigureAwait(false);
                            }

                            var tagsForAction = targetHwnd == hwndSeenByLive
                                ? tagsSeenByLive
                                : latestTags;

                            if (mutatingActionExecuted &&
                                (action.Kind is LiveToolActionKind.ExecuteIntent or
                                    LiveToolActionKind.FocusWindow or
                                    LiveToolActionKind.AppAction or
                                    LiveToolActionKind.AppAgent or
                                    LiveToolActionKind.ClickTag or
                                    LiveToolActionKind.HoverTag or
                                    LiveToolActionKind.TypeIntoTag or
                                    LiveToolActionKind.TypeAtCoords))
                            {
                                _runLog?.Log(
                                    "guard",
                                    $"live-batch-stopped after=previous-mutating-action skipped={call.Name}");
                                await session.SendToolResponsesAsync(
                                    [new LiveToolResult(call.Id, call.Name, new
                                    {
                                        ok = false,
                                        skipped = true,
                                        note = "Paused batch after first screen-changing action — inspect the fresh screenshot and updatedTags before taking the next step."
                                    })],
                                    ct).ConfigureAwait(false);
                                continue;
                            }

                            if (!IsLiveClickToolAction(action))
                            {
                                ResetRepeatClick();
                            }

                            switch (action.Kind)
                            {
                                case LiveToolActionKind.Done:
                                    if (taskContext.IsModelAuthored)
                                    {
                                        if (taskContext.Checklist.Count > 1)
                                        {
                                            var missingStepIndex = -1;
                                            for (var index = 0; index < taskContext.Checklist.Count; index++)
                                            {
                                                var item = taskContext.Checklist[index];
                                                if (!item.Completed &&
                                                    !TaskContext.IsReadOrAnswerItem(item) &&
                                                    taskContext.ChecklistNudgesUsed.GetValueOrDefault(index) == 0)
                                                {
                                                    missingStepIndex = index;
                                                    break;
                                                }
                                            }

                                            if (missingStepIndex >= 0)
                                            {
                                                var missingStep = taskContext.Checklist[missingStepIndex];
                                                taskContext.ChecklistNudgesUsed[missingStepIndex] = 1;
                                                await session.SendToolResponsesAsync(
                                                    [new LiveToolResult(
                                                        call.Id,
                                                        call.Name,
                                                        new
                                                        {
                                                            ok = false,
                                                            incomplete = true,
                                                            pendingStep = missingStep.Text,
                                                            progressChecklist = taskContext.FormatActiveProgress(),
                                                            note = $"Checklist step still incomplete ('{missingStep.Text}'). Finish and verify all pending checklist steps before calling done."
                                                        })],
                                                    ct).ConfigureAwait(false);
                                                break;
                                            }
                                        }
                                    }
                                    else
                                    {
                                        var pendingStepIndex = taskContext.Checklist.FindIndex(item =>
                                            !item.Completed &&
                                            !TaskContext.IsReadOrAnswerItem(item) &&
                                            TaskContext.IsDestinationItem(item));
                                        if (taskContext.Checklist.Count > 1 &&
                                            pendingStepIndex >= 0 &&
                                            taskContext.ChecklistNudgesUsed.GetValueOrDefault(pendingStepIndex) == 0)
                                        {
                                            var pendingStep = taskContext.Checklist[pendingStepIndex];
                                            if (!taskContext.HasKeywordMatch(
                                                    pendingStep,
                                                    GetActiveDestinationText(taskContext.PinnedHwnd)))
                                            {
                                                taskContext.ChecklistNudgesUsed[pendingStepIndex] = 1;
                                                await session.SendToolResponsesAsync(
                                                    [new LiveToolResult(
                                                        call.Id,
                                                        call.Name,
                                                        new
                                                        {
                                                            ok = false,
                                                            incomplete = true,
                                                            pendingStep = pendingStep.Text,
                                                            note = $"Step still appears incomplete ('{pendingStep.Text}'). Look on screen or call find_ui before calling done."
                                                        })],
                                                    ct).ConfigureAwait(false);
                                                break;
                                            }
                                        }

                                        if (taskContext.Checklist.Count > 1)
                                        {
                                            var failedStepIndex = -1;
                                            foreach (var candidateIndex in taskContext.FailedOrUnverifiedSteps
                                                         .OrderBy(index => index))
                                            {
                                                if (candidateIndex >= 0 &&
                                                    candidateIndex < taskContext.Checklist.Count &&
                                                    !taskContext.Checklist[candidateIndex].Completed &&
                                                    taskContext.ChecklistNudgesUsed.GetValueOrDefault(candidateIndex) == 0)
                                                {
                                                    failedStepIndex = candidateIndex;
                                                    break;
                                                }
                                            }

                                            if (failedStepIndex >= 0)
                                            {
                                                var failedStep = taskContext.Checklist[failedStepIndex];
                                                taskContext.ChecklistNudgesUsed[failedStepIndex] = 1;
                                                await session.SendToolResponsesAsync(
                                                    [new LiveToolResult(
                                                        call.Id,
                                                        call.Name,
                                                        new
                                                        {
                                                            ok = false,
                                                            incomplete = true,
                                                            pendingStep = failedStep.Text,
                                                            progressChecklist = taskContext.FormatActiveProgress(),
                                                            note = $"Step '{failedStep.Text}' was not completed or verified. Complete and verify it before calling done."
                                                        })],
                                                    ct).ConfigureAwait(false);
                                                break;
                                            }
                                        }
                                    }

                                    if (anyActionAttempted && (actionsTaken == 0 || lastActionFailed))
                                    {
                                        if (!completionNudged)
                                        {
                                            completionNudged = true;
                                            var error = actionsTaken == 0
                                                ? "No action succeeded yet. Take another action on the latest screenshot, verify it visually, or call cannot_do(reason)."
                                                : "The last action failed. Retry on the latest screenshot, verify it visually, or call cannot_do(reason).";
                                            await session
                                                .SendToolResponsesAsync(
                                                    [new LiveToolResult(call.Id, call.Name, new { ok = false, error })],
                                                    ct)
                                                .ConfigureAwait(false);
                                            break;
                                        }

                                        return FinishLiveFailure("status=live-failed", "done-unverified");
                                    }

                                    if (_judge is not null)
                                    {
                                        // Pure on-disk file_agent work: skip visual
                                        // Judge when no window was opened, since
                                        // disk changes happened off-screen.
                                        if (fileAgentVerified &&
                                            !fileAgentOpenedWindow &&
                                            !GoalRequestsOpenWindow(goal))
                                        {
                                            _runLog?.Log(
                                                "result",
                                                $"status=live-done reason=file-agent-on-disk actions={actionsTaken} goal=\"{Truncate(goal, 120)}\"");
                                            var message = string.IsNullOrWhiteSpace(action.Text)
                                                ? "Done."
                                                : action.Text.Trim();
                                            _hudAdapter.ShowResult(message);
                                            var success = StatusNarrator.For(StatusPhase.Success);
                                            RaiseStatus(success);
                                            _hudAdapter.SetIdle(success);
                                            return new LiveGoalOutcome(
                                                LiveGoalResult.Completed,
                                                history,
                                                targetHwnd);
                                        }

                                        // Empty desktop + pure greeting/question +
                                        // no actions taken: there is nothing to
                                        // verify visually, so complete cleanly
                                        // without sending a 0-byte image to the Judge.
                                        if (actionsTaken == 0 &&
                                            latestFrame.PngBytes.Length == 0 &&
                                            IsPureGreetingOrQuestion(goal))
                                        {
                                            _runLog?.Log(
                                                "result",
                                                $"status=live-done reason=empty-desktop-pure-question actions=0 goal=\"{Truncate(goal, 120)}\"");
                                            var message = string.IsNullOrWhiteSpace(action.Text)
                                                ? "Done."
                                                : action.Text.Trim();
                                            _hudAdapter.ShowResult(message);
                                            var status = StatusNarrator.For(StatusPhase.Success);
                                            RaiseStatus(status);
                                            _hudAdapter.SetIdle(status);
                                            return new LiveGoalOutcome(
                                                LiveGoalResult.Completed,
                                                history,
                                                targetHwnd);
                                        }

                                        var (judgeFrame, judgeHwnd) = CaptureTargetWindow(targetHwnd);
                                        RetargetTo(judgeHwnd);
                                        var judgeAfter = judgeFrame ?? latestFrame;
                                        GoalJudgment judgment;
                                        try
                                        {
                                            judgment = await _judge
                                                .VerifyGoalAsync(
                                                    goal,
                                                    captured,
                                                    judgeAfter,
                                                    history,
                                                    milestoneFrames,
                                                    ct,
                                                    action.Text)
                                                .ConfigureAwait(false);
                                        }
                                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                        {
                                            throw;
                                        }
                                        catch (Exception ex)
                                        {
                                            _runLog?.LogException(
                                                "judge",
                                                ex,
                                                "phase=live-verify-goal");
                                            judgment = new GoalJudgment(
                                                false,
                                                0d,
                                                0d,
                                                ex.Message,
                                                WasEvaluated: false);
                                        }

                                        if (!judgment.WasEvaluated)
                                        {
                                            if (actionsTaken == 0 ||
                                                lastActionFailed ||
                                                !anyActionVerified)
                                            {
                                                // No verified success means an
                                                // unevaluated Judge is not
                                                // evidence of completion.
                                                _runLog?.Log(
                                                    "judge",
                                                    "phase=live-verify-goal evaluated=false reason=judge-unavailable");
                                                return EscalateToDoer("judge-unavailable");
                                            }
                                        }
                                        else if (!judgment.Achieved)
                                        {
                                            var tiebreaker = await TryTiebreakerAsync(
                                                    judgeAfter,
                                                    judgment,
                                                    action.Text)
                                                .ConfigureAwait(false);
                                            if (tiebreaker.Achieved)
                                            {
                                                _runLog?.Log(
                                                    "judge",
                                                    "phase=live-verify-goal evaluated=true achieved=false " +
                                                    $"probability={judgment.Probability:0.###} tiebreaker=override");
                                            }
                                            else
                                            {
                                                var tiebreakerMissing = tiebreaker.MissingReason?.Trim();
                                                var tiebreakerHintDue =
                                                    !string.IsNullOrWhiteSpace(tiebreakerMissing) &&
                                                    !tiebreakerHintSent;
                                                RememberTiebreakerMissing(tiebreakerMissing);
                                                if (tiebreakerHintDue)
                                                {
                                                    tiebreakerHintSent = true;
                                                }

                                                judgeRejections++;
                                                _runLog?.Log(
                                                    "judge",
                                                    $"phase=live-verify-goal evaluated=true achieved=false " +
                                                    $"probability={judgment.Probability:0.###} " +
                                                    $"rejections={judgeRejections}");

                                                if (judgeRejections > MaxLiveJudgeRejections &&
                                                    !tiebreakerHintDue)
                                                {
                                                    _runLog?.Log(
                                                        "result",
                                                        "status=live-judge-rejected kind=escalate");
                                                    return EscalateToDoer("judge-rejections");
                                                }

                                                // Re-ground and send a fresh annotated
                                                // frame so the model can see the
                                                // missing step(s) before retrying.
                                                groundings = await GroundLiveAsync(
                                                        judgeFrame ?? latestFrame,
                                                        judgeHwnd)
                                                    .ConfigureAwait(false);
                                                if (judgeFrame is not null)
                                                {
                                                    latestFrame = judgeFrame;
                                                    var annotated = await AnnotateLiveAsync(
                                                            judgeFrame,
                                                            groundings,
                                                            judgeHwnd)
                                                        .ConfigureAwait(false);
                                                    latestTags = annotated.Tags;
                                                    latestAnnotatedBytes = annotated.PngBytes;
                                                    latestAnnotatedMime = annotated.MimeType;
                                                    if (latestAnnotatedBytes is { Length: > 0 } &&
                                                        framesSent < MaxLiveFrames)
                                                    {
                                                        await SendLiveFrameAsync(
                                                                session,
                                                                latestAnnotatedBytes,
                                                                latestAnnotatedMime,
                                                                ct)
                                                            .ConfigureAwait(false);
                                                        framesSent++;
                                                    }
                                                }

                                                var rejectionError = judgeRejections >= 2
                                                    ? LiveJudgeRejectionError
                                                    : LiveJudgeRejectionErrorFirst;
                                                if (!string.IsNullOrWhiteSpace(tiebreaker.MissingReason))
                                                {
                                                    rejectionError =
                                                        $"{rejectionError} Tiebreaker missing: {tiebreaker.MissingReason}";
                                                }

                                                await session
                                                    .SendToolResponsesAsync(
                                                        [
                                                            new LiveToolResult(
                                                                call.Id,
                                                                call.Name,
                                                                new
                                                                {
                                                                    ok = false,
                                                                    achieved = false,
                                                                    error = rejectionError
                                                                })
                                                        ],
                                                        ct)
                                                    .ConfigureAwait(false);
                                                if (tiebreakerHintDue)
                                                {
                                                    await SendTiebreakerHintAsync(tiebreakerMissing!)
                                                        .ConfigureAwait(false);
                                                }
                                                break;
                                            }
                                        }

                                        _runLog?.Log(
                                            "judge",
                                            $"phase=live-verify-goal evaluated={judgment.WasEvaluated} " +
                                            $"achieved={judgment.Achieved} " +
                                            $"probability={judgment.Probability:0.###}");
                                    }

                                    _hudAdapter.ShowResult(action.Text ?? "Done.");
                                    _runLog?.Log("result", "status=live-done");
                                    var done = StatusNarrator.For(StatusPhase.Success);
                                    RaiseStatus(done);
                                    _hudAdapter.SetIdle(done);
                                    return new LiveGoalOutcome(
                                        LiveGoalResult.Completed,
                                        history,
                                        targetHwnd);

                                case LiveToolActionKind.CannotDo:
                                    _hudAdapter.ShowResult(action.Text ?? "I can't do that.");
                                    _runLog?.Log("result", "status=live-cannot-do");
                                    return EscalateToDoer("cannot_do");

                                case LiveToolActionKind.ConsultPlanner:
                                {
                                    var (consultFrame, consultHwnd) = CaptureTargetWindow(targetHwnd);
                                    RetargetTo(consultHwnd);
                                    var consultGrounding =
                                        await GroundLiveAsync(
                                                consultFrame ?? latestFrame,
                                                consultHwnd)
                                            .ConfigureAwait(false);
                                    var plannerQuestion =
                                        $"{goal}\nLive assistant question: {action.Text}";
                                    if (workingNotes.Count > 0)
                                    {
                                        plannerQuestion +=
                                            "\nLive scratchpad notes:\n- " +
                                            string.Join("\n- ", workingNotes);
                                    }

                                    var planned = await ConsultPlannerAsync(
                                            plannerQuestion,
                                            consultGrounding,
                                            consultFrame ?? latestFrame,
                                            history,
                                            ct)
                                        .ConfigureAwait(false);

                                    object EnrichIntent(ActionIntent intent)
                                    {
                                        var target = (intent.Target ?? string.Empty).Trim();
                                        UIElement? matched = null;
                                        if (target.Length > 0)
                                        {
                                            matched = consultGrounding?.FirstOrDefault(element =>
                                                element is not null &&
                                                ((!string.IsNullOrWhiteSpace(element.Id) &&
                                                  string.Equals(element.Id, target, StringComparison.OrdinalIgnoreCase)) ||
                                                 (!string.IsNullOrWhiteSpace(element.Name) &&
                                                  string.Equals(element.Name, target, StringComparison.OrdinalIgnoreCase))));
                                        }

                                        string? name = matched?.Name;
                                        int? tag = null;
                                        if (matched is not null && latestTags is not null)
                                        {
                                            var tagged = latestTags.FirstOrDefault(item =>
                                                item?.Element is not null &&
                                                ((!string.IsNullOrWhiteSpace(matched.Id) &&
                                                  string.Equals(item.Element.Id, matched.Id, StringComparison.OrdinalIgnoreCase)) ||
                                                 (string.Equals(item.Element.Name, matched.Name, StringComparison.OrdinalIgnoreCase) &&
                                                  string.Equals(item.Element.ControlType, matched.ControlType, StringComparison.OrdinalIgnoreCase) &&
                                                  Math.Abs(item.Element.BoundingBox.X - matched.BoundingBox.X) < 1d &&
                                                  Math.Abs(item.Element.BoundingBox.Y - matched.BoundingBox.Y) < 1d)));
                                            if (tagged is not null)
                                            {
                                                tag = tagged.Tag;
                                            }
                                        }

                                        double? x = null;
                                        double? y = null;
                                        if (matched is not null && consultFrame is not null &&
                                            consultFrame.Width > 0 && consultFrame.Height > 0)
                                        {
                                            var box = matched.BoundingBox;
                                            var isOcr = string.Equals(
                                                matched.GetSource(),
                                                "ocr",
                                                StringComparison.OrdinalIgnoreCase);
                                            var originX = isOcr ? 0d : consultFrame.X;
                                            var originY = isOcr ? 0d : consultFrame.Y;
                                            var centerX = box.X + (box.Width / 2d) - originX;
                                            var centerY = box.Y + (box.Height / 2d) - originY;
                                            x = SafeJson.Finite(Math.Clamp(centerX / consultFrame.Width, 0d, 1d));
                                            y = SafeJson.Finite(Math.Clamp(centerY / consultFrame.Height, 0d, 1d));
                                        }
                                        else if (intent.Parameters is not null)
                                        {
                                            if (double.TryParse(
                                                    GetParameter(intent.Parameters, "x"),
                                                    NumberStyles.Float,
                                                    CultureInfo.InvariantCulture,
                                                    out var parsedX))
                                            {
                                                x = SafeJson.Finite(parsedX);
                                            }

                                            if (double.TryParse(
                                                    GetParameter(intent.Parameters, "y"),
                                                    NumberStyles.Float,
                                                    CultureInfo.InvariantCulture,
                                                    out var parsedY))
                                            {
                                                y = SafeJson.Finite(parsedY);
                                            }
                                        }

                                        return new
                                        {
                                            actionType = intent.ActionType,
                                            target = intent.Target,
                                            parameters = intent.Parameters,
                                            name,
                                            tag,
                                            x,
                                            y
                                        };
                                    }

                                    object response = planned is null
                                        ? new { ok = false, note = "planner unavailable" }
                                        : new
                                        {
                                            ok = true,
                                            answer = planned.AnswerText,
                                            intents = planned.Intents.Select(EnrichIntent).ToArray()
                                        };
                                    await session.SendToolResponsesAsync(
                                        [new LiveToolResult(call.Id, call.Name, response)],
                                        ct).ConfigureAwait(false);
                                    break;
                                }

                                case LiveToolActionKind.ExecuteIntent:
                                {
                                    var intent = action.Intent!;
                                    if (string.Equals(
                                            intent.ActionType?.Trim(),
                                            "scroll",
                                            StringComparison.OrdinalIgnoreCase) &&
                                        intent.Parameters is not null &&
                                        (intent.Parameters.ContainsKey("tag") ||
                                         intent.Parameters.ContainsKey("id")))
                                    {
                                        UIElement? scrollElement = null;
                                        if (intent.Parameters.TryGetValue("tag", out var rawScrollTag))
                                        {
                                            if (!int.TryParse(
                                                    rawScrollTag,
                                                    NumberStyles.Integer,
                                                    CultureInfo.InvariantCulture,
                                                    out var scrollTag) ||
                                                scrollTag < 1)
                                            {
                                                await session.SendToolResponsesAsync(
                                                    [
                                                        new LiveToolResult(
                                                            call.Id,
                                                            call.Name,
                                                            new
                                                            {
                                                                ok = false,
                                                                error = "scroll tag must be a positive integer."
                                                            })
                                                    ],
                                                    ct).ConfigureAwait(false);
                                                break;
                                            }

                                            if (!TryResolveTaggedElement(
                                                    tagsForAction,
                                                    scrollTag,
                                                    out scrollElement,
                                                    out var scrollTagError))
                                            {
                                                await session.SendToolResponsesAsync(
                                                    [
                                                        new LiveToolResult(
                                                            call.Id,
                                                            call.Name,
                                                            new
                                                            {
                                                                ok = false,
                                                                error = scrollTagError
                                                            })
                                                    ],
                                                    ct).ConfigureAwait(false);
                                                break;
                                            }
                                        }
                                        else if (intent.Parameters.TryGetValue("id", out var rawScrollId))
                                        {
                                            var scrollId = (rawScrollId ?? string.Empty).Trim();
                                            scrollElement = FindGroundedElementById(groundings, scrollId);
                                            if (scrollElement is null)
                                            {
                                                scrollElement = latestTags?
                                                    .FirstOrDefault(tagged =>
                                                        tagged?.Element is not null &&
                                                        string.Equals(
                                                            (tagged.Element.Id ?? string.Empty).Trim(),
                                                            scrollId,
                                                            StringComparison.OrdinalIgnoreCase))
                                                    ?.Element;
                                            }

                                            if (scrollElement is null)
                                            {
                                                await session.SendToolResponsesAsync(
                                                    [
                                                        new LiveToolResult(
                                                            call.Id,
                                                            call.Name,
                                                            new
                                                            {
                                                                ok = false,
                                                                error = $"Unknown element id '{scrollId}' for scroll."
                                                            })
                                                    ],
                                                    ct).ConfigureAwait(false);
                                                break;
                                            }
                                        }

                                        if (scrollElement is null)
                                        {
                                            await session.SendToolResponsesAsync(
                                                [
                                                    new LiveToolResult(
                                                        call.Id,
                                                        call.Name,
                                                        new
                                                        {
                                                            ok = false,
                                                            error = "Unknown scroll target."
                                                        })
                                                ],
                                                ct).ConfigureAwait(false);
                                            break;
                                        }

                                        if (!TryResolveElementCenter(
                                                scrollElement,
                                                latestFrame,
                                                out var scrollX,
                                                out var scrollY,
                                                out var scrollError))
                                        {
                                            await session.SendToolResponsesAsync(
                                                [
                                                    new LiveToolResult(
                                                        call.Id,
                                                        call.Name,
                                                        new
                                                        {
                                                            ok = false,
                                                            error = scrollError
                                                        })
                                                ],
                                                ct).ConfigureAwait(false);
                                            break;
                                        }

                                        var resolvedScrollParameters =
                                            new Dictionary<string, string>(intent.Parameters);
                                        resolvedScrollParameters.Remove("tag");
                                        resolvedScrollParameters.Remove("id");
                                        resolvedScrollParameters["x"] =
                                            scrollX.ToString("R", CultureInfo.InvariantCulture);
                                        resolvedScrollParameters["y"] =
                                            scrollY.ToString("R", CultureInfo.InvariantCulture);
                                        intent = new ActionIntent
                                        {
                                            ActionType = "scroll",
                                            Target = string.Empty,
                                            Parameters = resolvedScrollParameters
                                        };
                                    }

                                    var searchUrl = GetSearchEngineOpenUrl(intent);
                                    if (searchUrl is not null)
                                    {
                                        var now = _utcNow();
                                        var normalizedSearchKey = NormalizeSearchQueryKey(searchUrl);
                                        if (taskContext.SearchedQueries.Contains(normalizedSearchKey))
                                        {
                                            _runLog?.Log("guard", $"search-duplicate blocked key=\"{normalizedSearchKey}\"");
                                            await session.SendToolResponsesAsync(
                                                [new LiveToolResult(
                                                    call.Id,
                                                    call.Name,
                                                    new
                                                    {
                                                        ok = false,
                                                        throttled = true,
                                                        error = "This search query was already opened for the current goal. Reuse the current results, scroll, or call find_ui(query)."
                                                    })],
                                                ct).ConfigureAwait(false);
                                            break;
                                        }

                                        if (taskContext.TotalSearchOpens >= TaskContext.MaxSearchOpens)
                                        {
                                            _runLog?.Log("guard", $"search-goal-cap blocked count={taskContext.TotalSearchOpens} key=\"{normalizedSearchKey}\"");
                                            await session.SendToolResponsesAsync(
                                                [new LiveToolResult(
                                                    call.Id,
                                                    call.Name,
                                                    new
                                                    {
                                                        ok = false,
                                                        throttled = true,
                                                        error = "The current goal has reached its search limit. Reuse the current results or call find_ui(query)."
                                                    })],
                                                ct).ConfigureAwait(false);
                                            break;
                                        }

                                        searchOpenTimes.RemoveAll(
                                            timestamp => now - timestamp >=
                                                TimeSpan.FromSeconds(SearchThrottleWindowSeconds));
                                        if (searchOpenTimes.Count >= SearchThrottleMaxOpens)
                                        {
                                            _runLog?.Log(
                                                "guard",
                                                $"search-throttle blocked count={SearchThrottleMaxOpens} " +
                                                $"window={SearchThrottleWindowSeconds}s url=\"{searchUrl}\"");
                                            await session
                                                .SendToolResponsesAsync(
                                                    [
                                                        new LiveToolResult(
                                                            call.Id,
                                                            call.Name,
                                                            new
                                                            {
                                                                ok = false,
                                                                throttled = true,
                                                                error = "Search URL limit reached (max 2 searches in 8s). Do NOT open another search tab right now — scroll down, call find_ui(query), or click a link already on the current page."
                                                            })
                                                    ],
                                                    ct)
                                                .ConfigureAwait(false);
                                            break;
                                        }

                                        searchOpenTimes.Add(now);
                                        taskContext.SearchedQueries.Add(normalizedSearchKey);
                                        taskContext.TotalSearchOpens++;
                                    }
                                    else
                                    {
                                        var openUrl = GetOpenUrlForThrottle(intent);
                                        var host = NormalizeSiteHost(openUrl);
                                        if (host is not null && openUrl is not null)
                                        {
                                            var now = _utcNow();
                                            if (recentSiteOpens.TryGetValue(host, out var lastOpened) &&
                                                now - lastOpened <
                                                    TimeSpan.FromSeconds(SameHostThrottleWindowSeconds))
                                            {
                                                _runLog?.Log(
                                                    "guard",
                                                    $"same-host-throttle blocked host={host} " +
                                                    $"window={SameHostThrottleWindowSeconds}s url=\"{openUrl}\"");
                                                await session
                                                    .SendToolResponsesAsync(
                                                        [
                                                            new LiveToolResult(
                                                                call.Id,
                                                                call.Name,
                                                                new
                                                                {
                                                                    ok = false,
                                                                    throttled = true,
                                                                    error = $"'{host}' was already opened moments ago. Do NOT open another tab for it — call wait(2) if it is still loading, click a control on screen, or call find_ui(query)."
                                                                })
                                                        ],
                                                        ct)
                                                    .ConfigureAwait(false);
                                                break;
                                            }

                                            recentSiteOpens[host] = now;
                                        }
                                    }

                                    intent = TrySnapWhitespaceClickCoords(
                                        intent,
                                        latestFrame,
                                        groundings);

                                    if (string.Equals(
                                            intent.ActionType?.Trim(),
                                            "click_element",
                                            StringComparison.OrdinalIgnoreCase))
                                    {
                                        var clickedElement = FindGroundedElementById(
                                            groundings,
                                            intent.Target);
                                        if (IsSelectedTabItem(clickedElement))
                                        {
                                            var selectedTarget = string.IsNullOrWhiteSpace(clickedElement!.Id)
                                                ? (intent.Target ?? string.Empty).Trim()
                                                : clickedElement.Id.Trim();
                                            _runLog?.Log(
                                                "guard",
                                                $"tab-already-selected target={selectedTarget}");
                                            await session.SendToolResponsesAsync(
                                                [
                                                    new LiveToolResult(
                                                        call.Id,
                                                        call.Name,
                                                        new
                                                        {
                                                            ok = true,
                                                            alreadySelected = true,
                                                            note = LiveAlreadySelectedTabNote
                                                        })
                                                ],
                                                ct).ConfigureAwait(false);
                                            break;
                                        }
                                    }

                                    if (IsRepeatClickBlocked(intent))
                                    {
                                        _runLog?.Log(
                                            "guard",
                                            "repeat-click blocked count=3");
                                        await session.SendToolResponsesAsync(
                                            [
                                                new LiveToolResult(
                                                    call.Id,
                                                    call.Name,
                                                    new
                                                    {
                                                        ok = false,
                                                        repeated = true,
                                                        error = LiveRepeatedClickError
                                                    })
                                            ],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var signature = GetActionSignature(intent);
                                    if (IsPingPongBlocked(signature))
                                    {
                                        _runLog?.Log(
                                            "guard",
                                            "ping-pong blocked cycle");
                                        await session.SendToolResponsesAsync(
                                            [
                                                new LiveToolResult(
                                                    call.Id,
                                                    call.Name,
                                                    new
                                                    {
                                                        ok = false,
                                                        repeated = true,
                                                        error = LivePingPongBlockedError
                                                    })
                                            ],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    RecordActionSignature(signature);

                                    var result = await RunLiveIntentAsync(
                                            intent,
                                            allowGroundingReuseAfterType: !action.PressEnter)
                                        .ConfigureAwait(false);
                                    if (result.Terminal is not null)
                                    {
                                        return result.Terminal;
                                    }

                                    var liveReceipt = result.Receipt!;
                                    var liveFrameUpdated = result.FrameUpdated;
                                    if (action.PressEnter &&
                                        liveReceipt.Status == ActionStatus.Success &&
                                        string.Equals(
                                            intent.ActionType?.Trim(),
                                            "type_text",
                                            StringComparison.OrdinalIgnoreCase))
                                    {
                                        var enterResult = await RunLiveIntentAsync(
                                                new ActionIntent
                                                {
                                                    ActionType = "key_combo",
                                                    Target = string.Empty,
                                                    Parameters = new Dictionary<string, string>
                                                    {
                                                        ["keys"] = "enter"
                                                    }
                                                })
                                            .ConfigureAwait(false);
                                        if (enterResult.Terminal is not null)
                                        {
                                            return enterResult.Terminal;
                                        }

                                        liveReceipt = enterResult.Receipt!;
                                        liveFrameUpdated |= enterResult.FrameUpdated;
                                    }

                                    mutatingActionExecuted = true;
                                    await SendActionFeedbackAsync(
                                            call,
                                            liveReceipt,
                                            liveFrameUpdated)
                                        .ConfigureAwait(false);
                                    awaitingFreshTurnAfterMutation = true;
                                    lastMutatingFeedbackUtc = _utcNow();
                                    break;
                                }

                                case LiveToolActionKind.AppAction:
                                {
                                    var appActionName = (action.Id ?? string.Empty).Trim();
                                    if (_appApiCatalog is null)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = "App actions are unavailable (no App API catalog configured)."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var appProcessName = latestFrame.ProcessName;
                                    var appWindowTitle = GetCurrentWindowTitle(targetHwnd);
                                    var appApiSpec = await GetAppApiSafeAsync(
                                            appProcessName,
                                            groundings,
                                            ct,
                                            appWindowTitle)
                                        .ConfigureAwait(false);
                                    var specAction = appApiSpec?.Actions.FirstOrDefault(candidate =>
                                        candidate is not null &&
                                        string.Equals(
                                            (candidate.Name ?? string.Empty).Trim(),
                                            appActionName,
                                            StringComparison.OrdinalIgnoreCase));
                                    if (specAction is null)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = $"Unknown app action '{appActionName}' for this app."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    if (!TryBuildAppApiIntent(
                                            specAction,
                                            action.Text,
                                            groundings,
                                            out var appIntent,
                                            out var appActionError,
                                            out var missingUiaTarget))
                                    {
                                        if (missingUiaTarget)
                                        {
                                            _appApiCatalog.Invalidate(appProcessName, appWindowTitle);
                                            sentAppApiKeys.Remove(
                                                FileAppApiCatalog.ResolveAppKey(
                                                    appProcessName,
                                                    appWindowTitle));
                                        }

                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = appActionError ?? "Unknown app action."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var builtAppIntent = appIntent!;
                                    if (IsRepeatClickBlocked(builtAppIntent))
                                    {
                                        _runLog?.Log(
                                            "guard",
                                            $"app-action repeat-click blocked action={appActionName}");
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                repeated = true,
                                                error = LiveRepeatedClickError
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var appSignature = GetActionSignature(builtAppIntent);
                                    if (IsPingPongBlocked(appSignature))
                                    {
                                        _runLog?.Log(
                                            "guard",
                                            $"app-action ping-pong blocked action={appActionName}");
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                repeated = true,
                                                error = LivePingPongBlockedError
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    RecordActionSignature(appSignature);
                                    var appActionContext = string.Join(
                                        ' ',
                                        new[]
                                        {
                                            appActionName,
                                            specAction.Name,
                                            specAction.TargetId,
                                            specAction.TargetName,
                                            specAction.Description
                                        }.Where(value => !string.IsNullOrWhiteSpace(value)));
                                    var appResult = await RunLiveIntentAsync(
                                            builtAppIntent,
                                            allowGroundingReuseAfterType: true,
                                            extraMatchContext: appActionContext)
                                        .ConfigureAwait(false);
                                    if (appResult.Terminal is not null)
                                    {
                                        return appResult.Terminal;
                                    }

                                    mutatingActionExecuted = true;
                                    await SendActionFeedbackAsync(
                                            call,
                                            appResult.Receipt!,
                                            appResult.FrameUpdated)
                                        .ConfigureAwait(false);
                                    awaitingFreshTurnAfterMutation = true;
                                    lastMutatingFeedbackUtc = _utcNow();
                                    break;
                                }

                                case LiveToolActionKind.AppAgent:
                                {
                                    var agentTask = (action.Text ?? string.Empty).Trim();
                                    if (agentTask.Length == 0)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = "app_agent requires task."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    if (_appAgentPlanner is null)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = "app_agent is not available."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    if (_appApiCatalog is null)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = "App actions are unavailable (no App API catalog configured)."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var agentProcessName = latestFrame.ProcessName;
                                    var agentWindowTitle = GetCurrentWindowTitle(targetHwnd);
                                    var agentResolvedKey = FileAppApiCatalog.ResolveAppKey(
                                        agentProcessName,
                                        agentWindowTitle);
                                    var agentApiSpec = await GetAppApiSafeAsync(
                                            agentProcessName,
                                            groundings,
                                            ct,
                                            agentWindowTitle)
                                        .ConfigureAwait(false);
                                    if (agentApiSpec?.Actions is null || agentApiSpec.Actions.Count == 0)
                                    {
                                        _runLog?.Log(
                                            "app-agent",
                                            $"app={agentResolvedKey} ok=False steps=0/0");
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new Dictionary<string, object?>
                                            {
                                                ["ok"] = false,
                                                ["error"] = "No App API actions are available for this app.",
                                                ["executedSteps"] = 0,
                                                ["totalSteps"] = 0
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    AppAgentPlan? agentPlan = null;
                                    try
                                    {
                                        agentPlan = await _appAgentPlanner
                                            .PlanAsync(agentTask, agentApiSpec, ct)
                                            .ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex)
                                    {
                                        _runLog?.LogException(
                                            "app-agent",
                                            ex,
                                            $"app={agentResolvedKey} phase=plan");
                                        agentPlan = null;
                                    }

                                    var agentSteps = agentPlan?.Steps is { Count: > 0 } plannedSteps
                                        ? plannedSteps.Take(12).ToList()
                                        : new List<AppAgentStep>();
                                    var totalAgentSteps = agentSteps.Count;
                                    if (agentPlan is null || totalAgentSteps == 0)
                                    {
                                        _runLog?.Log(
                                            "app-agent",
                                            $"app={agentResolvedKey} ok=False steps=0/{totalAgentSteps}");
                                        var emptyPlanError = agentPlan is null
                                            ? "app_agent could not plan this task."
                                            : !string.IsNullOrWhiteSpace(agentPlan.Summary)
                                                ? agentPlan.Summary
                                                : "app_agent planned no steps.";
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new Dictionary<string, object?>
                                            {
                                                ["ok"] = false,
                                                ["error"] = emptyPlanError,
                                                ["summary"] = agentPlan?.Summary ?? string.Empty,
                                                ["executedSteps"] = 0,
                                                ["totalSteps"] = totalAgentSteps
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var executedAgentSteps = 0;
                                    var agentFrameUpdated = false;
                                    ExecutionReceipt? agentLastReceipt = null;
                                    string? agentError = null;
                                    var agentAllSucceeded = true;
                                    for (var agentIndex = 0; agentIndex < totalAgentSteps; agentIndex++)
                                    {
                                        var agentStep = agentSteps[agentIndex];
                                        var agentStepAction = (agentStep?.Action ?? string.Empty).Trim();
                                        var agentSpecAction = agentApiSpec.Actions.FirstOrDefault(candidate =>
                                            candidate is not null &&
                                            string.Equals(
                                                (candidate.Name ?? string.Empty).Trim(),
                                                agentStepAction,
                                                StringComparison.OrdinalIgnoreCase));
                                        if (agentSpecAction is null)
                                        {
                                            agentAllSucceeded = false;
                                            agentError =
                                                $"Unknown app action '{agentStepAction}' in app_agent step {agentIndex + 1}.";
                                            break;
                                        }

                                        if (!TryBuildAppApiIntent(
                                                agentSpecAction,
                                                agentStep?.Text,
                                                groundings,
                                                out var agentStepIntent,
                                                out var agentStepError,
                                                out var agentMissingUiaTarget))
                                        {
                                            if (agentMissingUiaTarget)
                                            {
                                                _appApiCatalog.Invalidate(
                                                    agentProcessName,
                                                    agentWindowTitle);
                                                sentAppApiKeys.Remove(
                                                    FileAppApiCatalog.ResolveAppKey(
                                                        agentProcessName,
                                                        agentWindowTitle));
                                            }

                                            agentAllSucceeded = false;
                                            agentError =
                                                $"app_agent step {agentIndex + 1} ({agentStepAction}): " +
                                                $"{agentStepError ?? "Unknown app action."}";
                                            break;
                                        }

                                        var agentStepContext = string.Join(
                                            ' ',
                                            new[]
                                            {
                                                agentStepAction,
                                                agentSpecAction.Name,
                                                agentSpecAction.TargetId,
                                                agentSpecAction.TargetName,
                                                agentSpecAction.Description
                                            }.Where(value => !string.IsNullOrWhiteSpace(value)));
                                        var agentStepResult = await RunLiveIntentAsync(
                                                agentStepIntent!,
                                                allowGroundingReuseAfterType: true,
                                                extraMatchContext: agentStepContext)
                                            .ConfigureAwait(false);
                                        if (agentStepResult.Terminal is not null)
                                        {
                                            return agentStepResult.Terminal;
                                        }

                                        var agentStepReceipt = agentStepResult.Receipt;
                                        if (agentStepReceipt is null)
                                        {
                                            agentAllSucceeded = false;
                                            agentError =
                                                $"app_agent step {agentIndex + 1} ({agentStepAction}) produced no receipt.";
                                            break;
                                        }

                                        agentFrameUpdated |= agentStepResult.FrameUpdated;
                                        if (agentStepReceipt.Status != ActionStatus.Success)
                                        {
                                            agentAllSucceeded = false;
                                            agentError = string.IsNullOrWhiteSpace(agentStepReceipt.Error)
                                                ? $"app_agent step {agentIndex + 1} ({agentStepAction}) failed with status {agentStepReceipt.Status}."
                                                : $"app_agent step {agentIndex + 1} ({agentStepAction}): {agentStepReceipt.Error}";
                                            agentLastReceipt = agentStepReceipt;
                                            break;
                                        }

                                        executedAgentSteps++;
                                        agentLastReceipt = agentStepReceipt;
                                    }

                                    agentAllSucceeded = agentAllSucceeded &&
                                            agentPlan.Done &&
                                            executedAgentSteps == totalAgentSteps &&
                                            agentError is null;
                                    _runLog?.Log(
                                        "app-agent",
                                        $"app={agentResolvedKey} ok={agentAllSucceeded} steps={executedAgentSteps}/{totalAgentSteps}");

                                    if (agentAllSucceeded && executedAgentSteps > 0)
                                    {
                                        var executedNames = agentSteps
                                            .Take(executedAgentSteps)
                                            .Select(s => s.Action)
                                            .ToArray();
                                        var appAgentMatchedContext = string.Join(
                                            ' ',
                                            new[] { agentPlan.Summary, action.Text, string.Join(" ", executedNames) }
                                            .Where(s => !string.IsNullOrWhiteSpace(s)));
                                        for (var i = 0; i < taskContext.Checklist.Count; i++)
                                        {
                                            var item = taskContext.Checklist[i];
                                            if (item.Completed || TaskContext.IsReadOrAnswerItem(item))
                                            {
                                                continue;
                                            }
                                            if (taskContext.HasKeywordMatch(item, appAgentMatchedContext))
                                            {
                                                taskContext.CompleteChecklistItem(i);
                                                taskContext.FailedOrUnverifiedSteps.Remove(i);
                                            }
                                        }
                                    }

                                    mutatingActionExecuted = true;
                                    if (agentLastReceipt is not null)
                                    {
                                        await SendActionFeedbackAsync(
                                                call,
                                                agentLastReceipt,
                                                agentFrameUpdated)
                                            .ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new Dictionary<string, object?>
                                            {
                                                ["ok"] = false,
                                                ["error"] = agentError ?? "app_agent could not execute any steps.",
                                                ["summary"] = agentPlan.Summary,
                                                ["executedSteps"] = 0,
                                                ["totalSteps"] = totalAgentSteps
                                            })],
                                            ct).ConfigureAwait(false);
                                    }

                                    awaitingFreshTurnAfterMutation = true;
                                    lastMutatingFeedbackUtc = _utcNow();
                                    break;
                                }

                                case LiveToolActionKind.SetChecklist:
                                {
                                    taskContext.ReplaceChecklist(action.Steps ?? Array.Empty<string>());
                                    _runLog?.Log(
                                        "checklist",
                                        $"source=live count={taskContext.Checklist.Count}");
                                    await session.SendToolResponsesAsync(
                                        [
                                            new LiveToolResult(
                                                call.Id,
                                                call.Name,
                                                new
                                                {
                                                    ok = true,
                                                    steps = taskContext.Checklist.Count,
                                                    progressChecklist = taskContext.FormatActiveProgress()
                                                })
                                        ],
                                        ct).ConfigureAwait(false);
                                    break;
                                }

                                case LiveToolActionKind.SaveNote:
                                {
                                    var note = action.Text ?? string.Empty;
                                    if (note.Length > MaxLiveWorkingNoteLength)
                                    {
                                        note = note[..MaxLiveWorkingNoteLength].TrimEnd();
                                    }

                                    note = note.Trim();
                                    if (note.Length > 0 &&
                                        !workingNotes.Contains(note, StringComparer.Ordinal))
                                    {
                                        if (workingNotes.Count < MaxLiveWorkingNotes)
                                        {
                                            workingNotes.Add(note);
                                            _runLog?.Log(
                                                "live",
                                                $"note saved count={workingNotes.Count}");
                                        }
                                        else
                                        {
                                            _runLog?.Log(
                                                "live",
                                                $"note limit reached count={workingNotes.Count}");
                                        }
                                    }

                                    await session.SendToolResponsesAsync(
                                        [
                                            new LiveToolResult(
                                                call.Id,
                                                call.Name,
                                                new
                                                {
                                                    ok = true,
                                                    workingNotes = workingNotes.ToArray(),
                                                    completedSteps = history.TakeLast(10).ToArray(),
                                                    tags = BuildLiveTagTable(
                                                        latestTags,
                                                        latestFrame,
                                                        latestNewlyAppearedKeys)
                                                })
                                        ],
                                        ct).ConfigureAwait(false);
                                    break;
                                }

                                case LiveToolActionKind.Wait:
                                {
                                    var seconds = double.IsFinite(action.Seconds)
                                        ? Math.Clamp(
                                            action.Seconds,
                                            SplashDownLiveTools.WaitMinSeconds,
                                            SplashDownLiveTools.WaitMaxSeconds)
                                        : SplashDownLiveTools.WaitDefaultSeconds;
                                    try
                                    {
                                        await _delayAsync(TimeSpan.FromSeconds(seconds), ct)
                                            .ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                                    {
                                        _runLog?.Log(
                                            "live",
                                            $"wait cancelled seconds={seconds:0.##}");
                                        throw;
                                    }

                                    var (waitedFrame, waitedHwnd) = CaptureTargetWindow(targetHwnd);
                                    RetargetTo(waitedHwnd);
                                    var waitedGrounding = await GroundLiveAsync(
                                            waitedFrame ?? latestFrame,
                                            waitedHwnd)
                                        .ConfigureAwait(false);
                                    groundings = waitedGrounding;
                                    var frameUpdated = false;
                                    if (waitedFrame is not null)
                                    {
                                        latestFrame = waitedFrame;
                                        var annotated = await AnnotateLiveAsync(
                                                waitedFrame,
                                                groundings,
                                                waitedHwnd)
                                            .ConfigureAwait(false);
                                        latestTags = annotated.Tags;
                                        latestAnnotatedBytes = annotated.PngBytes;
                                        latestAnnotatedMime = annotated.MimeType;
                                        frameUpdated = true;
                                    }

                                    var waitedTags = BuildLiveTagTable(
                                        latestTags,
                                        latestFrame,
                                        latestNewlyAppearedKeys);
                                    await session
                                        .SendToolResponsesAsync(
                                            [
                                                new LiveToolResult(
                                                    call.Id,
                                                    call.Name,
                                                    new
                                                    {
                                                        ok = true,
                                                        waitedSeconds = seconds,
                                                        tags = waitedTags,
                                                        openWindows = BuildOpenWindowsSummary(),
                                                        completedSteps = history.TakeLast(10).ToArray(),
                                                        workingNotes = workingNotes.ToArray()
                                                    })
                                            ],
                                            ct)
                                        .ConfigureAwait(false);
                                    if (frameUpdated &&
                                        latestAnnotatedBytes is { Length: > 0 } &&
                                        framesSent < MaxLiveFrames)
                                    {
                                        await SendLiveFrameAsync(
                                                session,
                                                latestAnnotatedBytes,
                                                latestAnnotatedMime,
                                                ct)
                                            .ConfigureAwait(false);
                                        framesSent++;
                                    }

                                    break;
                                }

                                case LiveToolActionKind.FindFiles:
                                {
                                    var folder = string.IsNullOrWhiteSpace(action.Folder)
                                        ? "downloads"
                                        : action.Folder.Trim().ToLowerInvariant();
                                    if (folder is not ("downloads" or "documents" or "desktop" or "pictures"))
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = "folder must be one of downloads, documents, desktop or pictures."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    IReadOnlyList<FileLookupEntry> entries;
                                    try
                                    {
                                        entries = _fileLookup.Find(folder, action.Text ?? string.Empty) ??
                                                  Array.Empty<FileLookupEntry>();
                                    }
                                    catch (Exception ex)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = $"find_files failed: {ex.Message}"
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    await session.SendToolResponsesAsync(
                                        [new LiveToolResult(call.Id, call.Name, new
                                        {
                                            ok = true,
                                            folder,
                                            query = action.Text ?? string.Empty,
                                            results = entries.Take(LocalFileLookup.MaxResults).Select(entry => new
                                            {
                                                name = entry.Name,
                                                path = entry.Path,
                                                sizeKb = entry.SizeKb,
                                                modifiedUtc = entry.ModifiedUtc
                                            }).ToArray()
                                        })],
                                        ct).ConfigureAwait(false);
                                    break;
                                }

                                case LiveToolActionKind.FileAgent:
                                {
                                    if (_fileAgent is null)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = "file_agent is not available."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    _hudAdapter.SetRunning("Working on files…");
                                    RaiseStatus(StatusNarrator.For(StatusPhase.Execute));

                                    lastTurnProgressUtc = _utcNow();
                                    var fileResult = await _fileAgent.RunAsync(action.Text ?? string.Empty, ct)
                                        .ConfigureAwait(false);
                                    _runLog?.Log(
                                        "file-agent",
                                        $"ok={fileResult.Ok} executed={fileResult.Executed.Count} opened={fileResult.OpenedPaths.Count}");

                                    var historyEntry = $"file_agent: {fileResult.Summary}";
                                    history.Add(historyEntry);

                                    if (fileResult.Ok && fileResult.Executed.Count > 0)
                                    {
                                        var succeededContext = string.Join(
                                            ' ',
                                            new[] { fileResult.Summary }
                                                .Concat(fileResult.Executed.Where(line =>
                                                    !line.StartsWith("FAILED ", StringComparison.OrdinalIgnoreCase)))
                                                .Concat(fileResult.OpenedPaths)
                                                .Where(line => !string.IsNullOrWhiteSpace(line)));
                                        var hasOpenedPaths = fileResult.OpenedPaths.Count > 0;
                                        for (var index = 0; index < taskContext.Checklist.Count; index++)
                                        {
                                            var item = taskContext.Checklist[index];
                                            if (item.Completed ||
                                                !taskContext.MatchesFileAgentStep(
                                                    item,
                                                    hasOpenedPaths,
                                                    succeededContext))
                                            {
                                                continue;
                                            }

                                            taskContext.CompleteChecklistItem(index);
                                            taskContext.FailedOrUnverifiedSteps.Remove(index);
                                        }

                                        actionsTaken++;
                                        anyActionVerified = true;
                                        consecutiveFailures = 0;
                                        plainTextNudges = 0;
                                        fileAgentVerified = true;
                                    }
                                    if (fileResult.OpenedPaths.Count > 0)
                                    {
                                        fileAgentOpenedWindow = true;
                                    }

                                    if (fileResult.OpenedPaths.Count > 0)
                                    {
                                        try
                                        {
                                            await Task.Delay(TimeSpan.FromMilliseconds(500), ct)
                                                .ConfigureAwait(false);
                                            var (openedFrame, openedHwnd) = CaptureTargetWindow(IntPtr.Zero);
                                            if (openedHwnd != IntPtr.Zero)
                                            {
                                                RetargetContextTo(openedHwnd);
                                            }
                                        }
                                        catch
                                        {
                                            // Best-effort retarget; don't fail the tool response.
                                        }
                                    }

                                    if (fileResult.Ok)
                                    {
                                        var fileResponse = new Dictionary<string, object?>
                                        {
                                            ["ok"] = true,
                                            ["summary"] = fileResult.Summary,
                                            ["executed"] = fileResult.Executed.ToArray(),
                                            ["openedPaths"] = fileResult.OpenedPaths.ToArray(),
                                            ["workingNotes"] = workingNotes.ToArray(),
                                            ["completedSteps"] = history.TakeLast(10).ToArray()
                                        };
                                        if (taskContext.Checklist.Count > 1)
                                        {
                                            fileResponse["progressChecklist"] = taskContext.FormatActiveProgress();
                                        }

                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, fileResponse)],
                                            ct).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        var fileErrorResponse = new Dictionary<string, object?>
                                        {
                                            ["ok"] = false,
                                            ["error"] = fileResult.Error ?? "file_agent failed.",
                                            ["summary"] = fileResult.Summary,
                                            ["executed"] = fileResult.Executed.ToArray()
                                        };
                                        if (taskContext.Checklist.Count > 1)
                                        {
                                            fileErrorResponse["progressChecklist"] = taskContext.FormatActiveProgress();
                                        }

                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, fileErrorResponse)],
                                            ct).ConfigureAwait(false);
                                    }
                                    break;
                                }

                                case LiveToolActionKind.FindUi:
                                {
                                    var queries = (action.Queries is { Length: > 0 }
                                            ? action.Queries
                                            : new[] { action.Text ?? string.Empty })
                                        .Where(query => !string.IsNullOrWhiteSpace(query))
                                        .Select(query => query.Trim())
                                        .Distinct(StringComparer.OrdinalIgnoreCase)
                                        .Take(6)
                                        .ToArray();
                                    if (queries.Length == 0)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = "find_ui requires query or queries."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var activeFrame = latestFrame!;
                                    IReadOnlyList<UiElementMatch> matches;
                                    try
                                    {
                                        matches = _uiElementFinder is not null
                                            ? await _uiElementFinder.FindElementsAsync(
                                                    targetHwnd,
                                                    queries,
                                                    groundings,
                                                    activeFrame,
                                                    UiaGrounder.DefaultFindMaxResults)
                                                .ConfigureAwait(false)
                                            : Array.Empty<UiElementMatch>();
                                    }
                                    catch (Exception ex)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = $"find_ui failed: {ex.Message}"
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    matches ??= Array.Empty<UiElementMatch>();
                                    if (matches.Count > 0)
                                    {
                                        var merged = new List<UIElement>(groundings);
                                        var existingIds = new HashSet<string>(
                                            merged
                                                .Where(element => !string.IsNullOrWhiteSpace(element.Id))
                                                .Select(element => element.Id),
                                            StringComparer.OrdinalIgnoreCase);
                                        foreach (var match in matches)
                                        {
                                            if (match.Element is null)
                                            {
                                                continue;
                                            }

                                            var element = match.Element;
                                            if (string.IsNullOrWhiteSpace(element.Id) &&
                                                !string.IsNullOrWhiteSpace(match.Id))
                                            {
                                                element = element with { Id = match.Id };
                                            }

                                            if (string.IsNullOrWhiteSpace(match.Id) ||
                                                existingIds.Add(match.Id))
                                            {
                                                merged.Add(element);
                                            }
                                        }

                                        groundings = merged;
                                    }

                                    if (matches.Count == 0)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = true,
                                                found = false,
                                                matches = Array.Empty<object>(),
                                                note = "No match for those keywords; try shorter keywords or scroll."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var payloads = matches
                                        .Take(15)
                                        .Select(match =>
                                        {
                                            var region = match.Region is "popup" or "main" or "sidebar" or "top_bar"
                                                ? match.Region
                                                : "main";
                                            var payload = new Dictionary<string, object?>
                                            {
                                                ["name"] = match.Name ?? string.Empty,
                                                ["controlType"] = match.ControlType ?? string.Empty,
                                                ["source"] = string.IsNullOrWhiteSpace(match.Source)
                                                    ? "uia"
                                                    : match.Source,
                                                ["region"] = region,
                                                ["matchedQueries"] = (match.MatchedQueries ?? queries)
                                                    .Where(query => !string.IsNullOrWhiteSpace(query))
                                                    .ToArray(),
                                                ["x"] = SafeJson.Finite(match.X),
                                                ["y"] = SafeJson.Finite(match.Y),
                                                ["width"] = SafeJson.Finite(match.Width),
                                                ["height"] = SafeJson.Finite(match.Height)
                                            };
                                            if (!string.IsNullOrWhiteSpace(match.Id))
                                            {
                                                payload["id"] = match.Id;
                                            }

                                            if (FindTagForMatch(latestTags, match) is { } tag)
                                            {
                                                payload["tag"] = tag;
                                            }

                                            if (!string.IsNullOrWhiteSpace(match.HelpText))
                                            {
                                                payload["helpText"] = match.HelpText;
                                            }

                                            if (!string.IsNullOrWhiteSpace(match.State))
                                            {
                                                payload["state"] = match.State;
                                            }

                                            return payload;
                                        })
                                        .ToArray();

                                    await session.SendToolResponsesAsync(
                                        [new LiveToolResult(call.Id, call.Name, new
                                        {
                                            ok = true,
                                            found = true,
                                            matches = payloads
                                        })],
                                        ct).ConfigureAwait(false);
                                    break;
                                }

                                case LiveToolActionKind.FocusWindow:
                                {
                                    var matched = FindOpenWindow(action.Text);
                                    if (matched is null)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                openWindows = BuildOpenWindowsSummary(),
                                                error = "Window not found; use launch_app if needed."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    _lastWasShellHotkey = false;
                                    if (_windowProvider is IWindowFocuser windowFocuser)
                                    {
                                        windowFocuser.EnsureForeground(matched.Hwnd);
                                    }

                                    await Task.Delay(WindowSwitchDelay, ct).ConfigureAwait(false);
                                    RetargetContextTo(matched.Hwnd);
                                    mutatingActionExecuted = true;
                                    history.Add(
                                        $"focus_window {matched.ProcessName}: " +
                                        $"{Truncate(matched.Title, 40)}");
                                    var focusMatchedIndex = taskContext.FindBestActionMatchIndex(
                                        matched.ProcessName + " " + matched.Title,
                                        out _);
                                    if (focusMatchedIndex >= 0)
                                    {
                                        taskContext.CompleteChecklistItem(focusMatchedIndex);
                                        taskContext.FailedOrUnverifiedSteps.Remove(focusMatchedIndex);
                                    }

                                    await RefreshSpeechJudgeFrameAsync().ConfigureAwait(false);
                                    var switchedShortcuts = await GetShortcutsSafeAsync(
                                            matched.ProcessName,
                                            groundings,
                                            ct)
                                        .ConfigureAwait(false);
                                    var switchedAppApi = await GetAppApiSafeAsync(
                                            matched.ProcessName,
                                            groundings,
                                            ct,
                                            matched.Title)
                                        .ConfigureAwait(false);
                                    if (switchedAppApi?.Actions.Count > 0)
                                    {
                                        sentAppApiKeys.Add(
                                            FileAppApiCatalog.ResolveAppKey(matched.ProcessName, matched.Title));
                                    }

                                    var focusResponse = new Dictionary<string, object?>
                                    {
                                        ["ok"] = true,
                                        ["focused"] = matched.Title,
                                        ["openWindows"] = BuildOpenWindowsSummary(),
                                        ["shortcuts"] = FormatShortcutsLine(matched.ProcessName, switchedShortcuts),
                                        ["appApi"] = FormatAppApiLine(matched.ProcessName, switchedAppApi, matched.Title),
                                        ["tags"] = BuildLiveTagTable(
                                            latestTags,
                                            latestFrame,
                                            latestNewlyAppearedKeys),
                                        ["completedSteps"] = history.TakeLast(10).ToArray()
                                    };
                                    if (workingNotes.Count > 0)
                                    {
                                        focusResponse["workingNotes"] = workingNotes.ToArray();
                                    }

                                    if (taskContext.Checklist.Count > 1)
                                    {
                                        focusResponse["progressChecklist"] = taskContext.FormatActiveProgress();
                                    }

                                    await session.SendToolResponsesAsync(
                                        [new LiveToolResult(call.Id, call.Name, focusResponse)],
                                        ct).ConfigureAwait(false);
                                    awaitingFreshTurnAfterMutation = true;
                                    lastMutatingFeedbackUtc = _utcNow();
                                    break;
                                }

                                case LiveToolActionKind.ClickTag:
                                {
                                    if (!TryResolveTaggedElement(
                                            tagsForAction,
                                            action.Tag ?? 0,
                                            out var element,
                                            out var tagError))
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = tagError
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    if (IsSelectedTabItem(element))
                                    {
                                        var selectedTarget = string.IsNullOrWhiteSpace(element!.Id)
                                            ? $"tag-{action.Tag}"
                                            : element.Id.Trim();
                                        _runLog?.Log(
                                            "guard",
                                            $"tab-already-selected target={selectedTarget}");
                                        await session.SendToolResponsesAsync(
                                            [
                                                new LiveToolResult(
                                                    call.Id,
                                                    call.Name,
                                                    new
                                                    {
                                                        ok = true,
                                                        alreadySelected = true,
                                                        note = LiveAlreadySelectedTabNote
                                                    })
                                            ],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var elementId = (element!.Id ?? string.Empty).Trim();
                                    ActionIntent clickIntent;
                                    if (elementId.Length > 0)
                                    {
                                        clickIntent = BuildClickElementIntent(elementId, action.ClickCount);
                                    }
                                    else
                                    {
                                        if (!TryResolveTaggedCenter(
                                                tagsForAction,
                                                latestFrame,
                                                action.Tag ?? 0,
                                                out var normalizedX,
                                                out var normalizedY,
                                                out tagError))
                                        {
                                            await session.SendToolResponsesAsync(
                                                [new LiveToolResult(call.Id, call.Name, new
                                                {
                                                    ok = false,
                                                    error = tagError
                                                })],
                                                ct).ConfigureAwait(false);
                                            break;
                                        }

                                        clickIntent = BuildClickCoordsIntent(
                                            normalizedX,
                                            normalizedY,
                                            action.ClickCount);
                                    }

                                    if (IsRepeatClickBlocked(clickIntent))
                                    {
                                        _runLog?.Log(
                                            "guard",
                                            "repeat-click blocked count=3");
                                        await session.SendToolResponsesAsync(
                                            [
                                                new LiveToolResult(
                                                    call.Id,
                                                    call.Name,
                                                    new
                                                    {
                                                        ok = false,
                                                        repeated = true,
                                                        error = LiveRepeatedClickError
                                                    })
                                            ],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var signature = GetActionSignature(clickIntent);
                                    if (IsPingPongBlocked(signature))
                                    {
                                        _runLog?.Log(
                                            "guard",
                                            "ping-pong blocked cycle");
                                        await session.SendToolResponsesAsync(
                                            [
                                                new LiveToolResult(
                                                    call.Id,
                                                    call.Name,
                                                    new
                                                    {
                                                        ok = false,
                                                        repeated = true,
                                                        error = LivePingPongBlockedError
                                                    })
                                            ],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    RecordActionSignature(signature);

                                    var result = await RunLiveIntentAsync(clickIntent)
                                        .ConfigureAwait(false);
                                    if (result.Terminal is not null)
                                    {
                                        return result.Terminal;
                                    }

                                    mutatingActionExecuted = true;
                                    await SendActionFeedbackAsync(
                                            call,
                                            result.Receipt!,
                                            result.FrameUpdated)
                                        .ConfigureAwait(false);
                                    awaitingFreshTurnAfterMutation = true;
                                    lastMutatingFeedbackUtc = _utcNow();
                                    break;
                                }

                                case LiveToolActionKind.HoverTag:
                                {
                                    if (!TryResolveTaggedElement(
                                            tagsForAction,
                                            action.Tag ?? 0,
                                            out var element,
                                            out var tagError))
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = tagError
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var elementId = (element!.Id ?? string.Empty).Trim();
                                    ActionIntent hoverIntent;
                                    if (elementId.Length > 0)
                                    {
                                        hoverIntent = BuildHoverElementIntent(elementId);
                                    }
                                    else
                                    {
                                        if (!TryResolveTaggedCenter(
                                                tagsForAction,
                                                latestFrame,
                                                action.Tag ?? 0,
                                                out var normalizedX,
                                                out var normalizedY,
                                                out tagError))
                                        {
                                            await session.SendToolResponsesAsync(
                                                [new LiveToolResult(call.Id, call.Name, new
                                                {
                                                    ok = false,
                                                    error = tagError
                                                })],
                                                ct).ConfigureAwait(false);
                                            break;
                                        }

                                        hoverIntent = BuildHoverCoordsIntent(normalizedX, normalizedY);
                                    }

                                    var result = await RunLiveIntentAsync(hoverIntent)
                                        .ConfigureAwait(false);
                                    if (result.Terminal is not null)
                                    {
                                        return result.Terminal;
                                    }

                                    mutatingActionExecuted = true;
                                    await SendActionFeedbackAsync(
                                            call,
                                            result.Receipt!,
                                            result.FrameUpdated)
                                        .ConfigureAwait(false);
                                    awaitingFreshTurnAfterMutation = true;
                                    lastMutatingFeedbackUtc = _utcNow();
                                    break;
                                }

                                case LiveToolActionKind.TypeIntoTag:
                                {
                                    if (!TryResolveTaggedElement(
                                            tagsForAction,
                                            action.Tag ?? 0,
                                            out var element,
                                            out var tagError))
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = tagError
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var elementId = (element!.Id ?? string.Empty).Trim();
                                    ActionIntent clickIntent;
                                    var typeTarget = elementId;
                                    if (elementId.Length > 0)
                                    {
                                        clickIntent = BuildClickElementIntent(elementId);
                                    }
                                    else
                                    {
                                        if (!TryResolveTaggedCenter(
                                                tagsForAction,
                                                latestFrame,
                                                action.Tag ?? 0,
                                                out var normalizedX,
                                                out var normalizedY,
                                                out tagError))
                                        {
                                            await session.SendToolResponsesAsync(
                                                [new LiveToolResult(call.Id, call.Name, new
                                                {
                                                    ok = false,
                                                    error = tagError
                                                })],
                                                ct).ConfigureAwait(false);
                                            break;
                                        }

                                        clickIntent = BuildClickCoordsIntent(normalizedX, normalizedY);
                                    }

                                    var clickResult = await RunLiveIntentAsync(clickIntent)
                                        .ConfigureAwait(false);
                                    if (clickResult.Terminal is not null)
                                    {
                                        return clickResult.Terminal;
                                    }

                                    var lastReceipt = clickResult.Receipt!;
                                    var frameUpdated = clickResult.FrameUpdated;

                                    if (lastReceipt.Status == ActionStatus.Success)
                                    {
                                        if (!string.IsNullOrWhiteSpace(typeTarget) &&
                                            FindGroundedElementById(groundings, typeTarget) is null &&
                                            !HasGroundingElementId(groundings, typeTarget))
                                        {
                                            typeTarget = string.Empty;
                                        }

                                        var typeIntent = new ActionIntent
                                        {
                                            ActionType = "type_text",
                                            Target = typeTarget,
                                            Parameters = new Dictionary<string, string>
                                            {
                                                ["text"] = action.Text ?? string.Empty
                                            }
                                        };
                                        if (action.Replace)
                                        {
                                            typeIntent.Parameters["replace"] = "true";
                                        }
                                        var typeResult = await RunLiveIntentAsync(
                                                typeIntent,
                                                allowGroundingReuseAfterType: !action.PressEnter)
                                            .ConfigureAwait(false);
                                        if (typeResult.Terminal is not null)
                                        {
                                            return typeResult.Terminal;
                                        }

                                        lastReceipt = typeResult.Receipt!;
                                        frameUpdated |= typeResult.FrameUpdated;

                                        if (lastReceipt.Status == ActionStatus.Success &&
                                            action.PressEnter)
                                        {
                                            var enterIntent = new ActionIntent
                                            {
                                                ActionType = "key_combo",
                                                Target = string.Empty,
                                                Parameters = new Dictionary<string, string>
                                                {
                                                    ["keys"] = "enter"
                                                }
                                            };
                                            var enterResult = await RunLiveIntentAsync(enterIntent)
                                                .ConfigureAwait(false);
                                            if (enterResult.Terminal is not null)
                                            {
                                                return enterResult.Terminal;
                                            }

                                            lastReceipt = enterResult.Receipt!;
                                            frameUpdated |= enterResult.FrameUpdated;
                                        }
                                    }

                                    mutatingActionExecuted = true;
                                    await SendActionFeedbackAsync(call, lastReceipt, frameUpdated)
                                        .ConfigureAwait(false);
                                    awaitingFreshTurnAfterMutation = true;
                                    lastMutatingFeedbackUtc = _utcNow();
                                    break;
                                }

                                case LiveToolActionKind.TypeAtCoords:
                                {
                                    if (action.X is not { } x || action.Y is not { } y)
                                    {
                                        await session.SendToolResponsesAsync(
                                            [new LiveToolResult(call.Id, call.Name, new
                                            {
                                                ok = false,
                                                error = "type_at_coords requires x and y."
                                            })],
                                            ct).ConfigureAwait(false);
                                        break;
                                    }

                                    var typeIntent = new ActionIntent
                                    {
                                        ActionType = "type_at_coords",
                                        Target = string.Empty,
                                        Parameters = new Dictionary<string, string>
                                        {
                                            ["text"] = action.Text ?? string.Empty,
                                            ["x"] = x.ToString("R", CultureInfo.InvariantCulture),
                                            ["y"] = y.ToString("R", CultureInfo.InvariantCulture)
                                        }
                                    };
                                    if (action.Replace)
                                    {
                                        typeIntent.Parameters["replace"] = "true";
                                    }
                                    var typeResult = await RunLiveIntentAsync(
                                            typeIntent,
                                            allowGroundingReuseAfterType: !action.PressEnter)
                                        .ConfigureAwait(false);
                                    if (typeResult.Terminal is not null)
                                    {
                                        return typeResult.Terminal;
                                    }

                                    var lastReceipt = typeResult.Receipt!;
                                    var frameUpdated = typeResult.FrameUpdated;
                                    if (lastReceipt.Status == ActionStatus.Success &&
                                        action.PressEnter)
                                    {
                                        var enterResult = await RunLiveIntentAsync(
                                                new ActionIntent
                                                {
                                                    ActionType = "key_combo",
                                                    Target = string.Empty,
                                                    Parameters = new Dictionary<string, string>
                                                    {
                                                        ["keys"] = "enter"
                                                    }
                                                })
                                            .ConfigureAwait(false);
                                        if (enterResult.Terminal is not null)
                                        {
                                            return enterResult.Terminal;
                                        }

                                        lastReceipt = enterResult.Receipt!;
                                        frameUpdated |= enterResult.FrameUpdated;
                                    }

                                    mutatingActionExecuted = true;
                                    await SendActionFeedbackAsync(call, lastReceipt, frameUpdated)
                                        .ConfigureAwait(false);
                                    awaitingFreshTurnAfterMutation = true;
                                    lastMutatingFeedbackUtc = _utcNow();
                                    break;
                                }

                                case LiveToolActionKind.Invalid:
                                    await session.SendToolResponsesAsync(
                                        [new LiveToolResult(call.Id, call.Name, new
                                        {
                                            ok = false,
                                            error = action.Error
                                        })],
                                        ct).ConfigureAwait(false);
                                    break;
                            }
                        }

                        // A slow tool (for example consult_planner) just made
                        // progress; reset the watchdog clock only after the
                        // tool finishes so the next streaming chunk is not
                        // mistaken for a stalled turn.
                        lastTurnProgressUtc = _utcNow();
                        break;
                    }

                    case LiveGoAwayEvent:
                        turns++;
                        _runLog?.Log("live", "goAway");
                        return await FinishFallbackAsync("goAway").ConfigureAwait(false);

                    default:
                        // LiveSetupComplete, tool-call cancellations and unknown
                        // frames are stream noise and must not consume a turn.
                        break;
                }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return await FailTransportAsync($"{ex.GetType().Name}: {ex.Message}")
                        .ConfigureAwait(false);
                }
            }

            return turns >= MaxLiveTurns
                ? await FailTransportAsync("turn limit").ConfigureAwait(false)
                : await FailTransportAsync("event limit").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (session is null)
            {
                await DiscardPendingLiveStartupAsync(sessionTask).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (session is null)
            {
                await DiscardPendingLiveStartupAsync(sessionTask).ConfigureAwait(false);
            }

            return FallbackToRest(
                $"{ex.GetType().Name}: {ex.Message}",
                history,
                targetHwnd,
                EffectiveVoiceGoal());
        }
        finally
        {
            // Exactly one per-prompt session: never leave it connected.
            if (session is not null)
            {
                await CloseAndDisposeLiveSessionAsync(session).ConfigureAwait(false);
                session = null;
            }
        }
    }

    private LiveGoalOutcome FallbackToRest(
        string reason,
        List<string> history,
        IntPtr targetHwnd,
        string? goalOverride = null)
    {
        // The five-minute Live cooldown is only for transport/connection,
        // goAway and quota failures. A capability escalation (cannot_do, nudge
        // limit, judge rejection) must not bench Live for the next goal.
        if (IsCooldownReason(reason))
        {
            _liveCooldownUntil = _utcNow() + _liveCooldown;
            _runLog?.Log(
                "live",
                $"fallback=rest reason={Truncate(reason, 200)} " +
                $"cooldown={(int)_liveCooldown.TotalMinutes}m");
        }
        else
        {
            _runLog?.Log(
                "live",
                $"fallback=rest reason={Truncate(reason, 200)} cooldown=none");
        }

        return new LiveGoalOutcome(
            LiveGoalResult.FallbackToRest,
            history,
            targetHwnd,
            goalOverride);
    }

    private static bool IsCooldownReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        return reason.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("transport", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("connect", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("socket", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("goAway", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("429", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("HttpRequestException", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("WebSocket", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Compact "ProcessName: Title" rows for the model so it can decide which
    /// already-open window to focus instead of launching a duplicate.
    /// </summary>
    private string[] BuildOpenWindowsSummary()
    {
        try
        {
            return _windowProvider.Enumerate()
                .Where(window =>
                    window is not null &&
                    !_exclusion.IsExcluded(window) &&
                    !IsOwnOrTerminalWindow(window) &&
                    window.Width >= MinUsableTargetWidth &&
                    window.Height >= MinUsableTargetHeight)
                .Take(MaxOpenWindows)
                .Select(window =>
                {
                    var title = (window.Title ?? string.Empty).Trim();
                    if (title.Length > MaxOpenWindowEntryLength)
                    {
                        title = title[..MaxOpenWindowEntryLength];
                    }

                    return $"{window.ProcessName}: {title}";
                })
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private CapturedWindow? FindOpenWindow(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var needle = query.Trim();
        try
        {
            var windows = _windowProvider.Enumerate()
                .Where(window =>
                    window is not null &&
                    !_exclusion.IsExcluded(window) &&
                    window.Width >= MinUsableTargetWidth &&
                    window.Height >= MinUsableTargetHeight);
            var lookupKey = Regex.Replace(needle, @"[^a-z0-9]+", string.Empty, RegexOptions.IgnoreCase);
            if (lookupKey is "clock" or "stopwatch" or "timer" or "alarms" or "alarmsclock")
            {
                return windows
                    .OrderBy(window => IsClockAppWindow(window) ? 0 : 1)
                    .FirstOrDefault(window => IsWindowLookupMatch(window, needle));
            }

            return windows.FirstOrDefault(window => IsWindowLookupMatch(window, needle));
        }
        catch
        {
            return null;
        }
    }

    private CapturedWindow? FindOpenWindowByHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return _windowProvider.Enumerate()
                .FirstOrDefault(window => window is not null && window.Hwnd == hwnd &&
                                          !_exclusion.IsExcluded(window));
        }
        catch
        {
            return null;
        }
    }

    private static bool IsOwnOrTerminalWindow(CapturedWindow window)
    {
        var process = window.ProcessName ?? string.Empty;
        var title = window.Title ?? string.Empty;
        return process.Contains("SplashDown", StringComparison.OrdinalIgnoreCase) ||
               process.Contains("WindowsTerminal", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("Windows Terminal", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWindowLookupMatch(CapturedWindow window, string query)
    {
        var process = window.ProcessName ?? string.Empty;
        var title = window.Title ?? string.Empty;
        var normalized = query.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }

        var key = Regex.Replace(normalized, @"[^a-z0-9]+", string.Empty, RegexOptions.IgnoreCase);
        var processKey = Regex.Replace(process, @"[^a-z0-9]+", string.Empty, RegexOptions.IgnoreCase);
        if (key is "clock" or "stopwatch" or "timer" or "alarms" or "alarmsclock")
        {
            return IsClockAppWindow(window) || title.Contains(normalized, StringComparison.OrdinalIgnoreCase);
        }

        if (key is "word" or "winword")
        {
            return processKey.Contains("winword", StringComparison.OrdinalIgnoreCase) ||
                   title.Contains("Microsoft Word", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(title.Trim(), "Word", StringComparison.OrdinalIgnoreCase);
        }

        if (key is "edge" or "msedge")
        {
            return processKey.Contains("msedge", StringComparison.OrdinalIgnoreCase) ||
                   title.Contains("Edge", StringComparison.OrdinalIgnoreCase);
        }

        return process.Contains(normalized, StringComparison.OrdinalIgnoreCase) ||
               title.Contains(normalized, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClockAppWindow(CapturedWindow window)
    {
        var processKey = Regex.Replace(
            window.ProcessName ?? string.Empty,
            @"[^a-z0-9]+",
            string.Empty,
            RegexOptions.IgnoreCase);
        return (window.Title ?? string.Empty).Contains("Clock", StringComparison.OrdinalIgnoreCase) ||
               processKey.Equals("time", StringComparison.OrdinalIgnoreCase) ||
               processKey.Equals("timeexe", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] LiveTextInputHints =
    [
        "Edit",
        "Document",
        "TextBox",
        "RichEdit",
        "ComboBox"
    ];

    private static readonly string[] LiveInteractiveControlHints =
    [
        "Button",
        "Hyperlink",
        "Link",
        "TabItem",
        "MenuItem",
        "CheckBox",
        "RadioButton",
        "Slider",
        "ListItem"
    ];

    private static readonly string[] ClickSnapTargetHints =
    [
        "Edit",
        "ComboBox",
        "Button",
        "Hyperlink",
        "Link",
        "TabItem",
        "MenuItem",
        "CheckBox",
        "RadioButton"
    ];

    private static readonly string[] ClickSnapInsideHints =
    [
        "Edit",
        "Document",
        "TextBox",
        "RichEdit",
        "ComboBox",
        "Button",
        "Hyperlink",
        "Link",
        "TabItem",
        "MenuItem",
        "CheckBox",
        "RadioButton",
        "Slider",
        "ListItem"
    ];

    private static readonly string[] ClickSnapExcludedContainerHints =
    [
        "Document",
        "Pane",
        "Window"
    ];

    private async Task<IReadOnlyDictionary<string, string>?> GetShortcutsSafeAsync(
        string? processName,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct)
    {
        if (_shortcutCatalog is null || string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        try
        {
            return await _shortcutCatalog
                .GetShortcutsAsync(processName, grounding, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static string? FormatShortcutsLine(
        string? processName,
        IReadOnlyDictionary<string, string>? shortcuts)
    {
        if (shortcuts is null || shortcuts.Count == 0)
        {
            return null;
        }

        var app = FileShortcutCatalog.NormalizeProcessName(processName);
        if (app.Length == 0)
        {
            app = "app";
        }

        var pairs = shortcuts
            .Take(FileShortcutCatalog.MaxReturnedPerApp)
            .Select(pair => $"{pair.Key}={pair.Value}");
        return $"Shortcuts ({app}): {string.Join(" | ", pairs)}";
    }

    private async Task<AppApiSpec?> GetAppApiSafeAsync(
        string? processName,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct,
        string? windowTitle = null)
    {
        if (_appApiCatalog is null || string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        try
        {
            return await _appApiCatalog
                .GetOrCompileAsync(processName, grounding, ct, windowTitle)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static string? FormatAppApiLine(
        string? processName,
        AppApiSpec? spec,
        string? windowTitle = null)
    {
        if (spec?.Actions is null || spec.Actions.Count == 0)
        {
            return null;
        }

        var app = FileAppApiCatalog.ResolveAppKey(processName, windowTitle);
        if (app.Length == 0 ||
            (string.Equals(app, "applicationframehost", StringComparison.OrdinalIgnoreCase) &&
             !string.IsNullOrWhiteSpace(spec.App)))
        {
            var specApp = FileShortcutCatalog.NormalizeProcessName(spec.App);
            if (specApp.Length > 0)
            {
                app = specApp;
            }
        }

        if (app.Length == 0)
        {
            app = "app";
        }

        var pairs = spec.Actions
            .Where(action => action is not null && !string.IsNullOrWhiteSpace(action.Name))
            .Take(24)
            .Select(action => $"{action.Name.Trim()}[{(action.Kind ?? string.Empty).Trim()}]");
        return $"App API ({app}): {string.Join(", ", pairs)}";
    }

    internal static bool TryBuildAppApiIntent(
        AppApiAction specAction,
        string? text,
        IReadOnlyList<UIElement>? currentGrounding,
        out ActionIntent? intent,
        out string? error,
        out bool missingUiaTarget)
    {
        intent = null;
        error = null;
        missingUiaTarget = false;
        if (specAction is null)
        {
            error = "Unknown app action.";
            return false;
        }

        var actionName = (specAction.Name ?? string.Empty).Trim();
        var specKind = (specAction.Kind ?? string.Empty).Trim().ToLowerInvariant();
        if (specKind == "hotkey")
        {
            var keys = (specAction.Keys ?? string.Empty).Trim();
            if (keys.Length == 0)
            {
                error = $"App action '{actionName}' has no keys.";
            }
            else
            {
                intent = new ActionIntent
                {
                    ActionType = "key_combo",
                    Target = string.Empty,
                    Parameters = new Dictionary<string, string> { ["keys"] = keys }
                };
            }
        }
        else if (specKind == "uia_click" || specKind == "uia_type")
        {
            if (specKind == "uia_type" && string.IsNullOrWhiteSpace(text))
            {
                error = "app_action with a uia_type action requires text.";
            }
            else
            {
                var matchedTarget = MatchAppApiTarget(specAction, currentGrounding);
                if (matchedTarget is null ||
                    string.IsNullOrWhiteSpace(matchedTarget.Id))
                {
                    missingUiaTarget = true;
                    var targetLabel = !string.IsNullOrWhiteSpace(specAction.TargetName)
                        ? specAction.TargetName.Trim()
                        : !string.IsNullOrWhiteSpace(specAction.TargetId)
                            ? specAction.TargetId.Trim()
                            : specAction.Name;
                    error =
                        $"Action target '{targetLabel}' not visible on current screen; use UI tags or find_ui.";
                }
                else if (specKind == "uia_click")
                {
                    intent = new ActionIntent
                    {
                        ActionType = "click_element",
                        Target = matchedTarget.Id.Trim(),
                        Parameters = new Dictionary<string, string>()
                    };
                }
                else
                {
                    intent = new ActionIntent
                    {
                        ActionType = "type_text",
                        Target = matchedTarget.Id.Trim(),
                        Parameters = new Dictionary<string, string>
                        {
                            ["text"] = text!
                        }
                    };
                }
            }
        }
        else
        {
            error = $"App action '{actionName}' has unsupported kind '{specAction.Kind}'.";
        }

        return intent is not null;
    }

    private static UIElement? MatchAppApiTarget(
        AppApiAction specAction,
        IReadOnlyList<UIElement>? groundings)
    {
        if (groundings is null || specAction is null)
        {
            return null;
        }

        var targetId = (specAction.TargetId ?? string.Empty).Trim();
        if (targetId.Length > 0)
        {
            foreach (var element in groundings)
            {
                if (element is not null &&
                    string.Equals((element.Id ?? string.Empty).Trim(), targetId, StringComparison.OrdinalIgnoreCase))
                {
                    return element;
                }
            }
        }

        var targetName = (specAction.TargetName ?? string.Empty).Trim();
        if (targetName.Length == 0)
        {
            return null;
        }

        var wantedType = (specAction.ControlType ?? string.Empty).Trim();
        UIElement? firstNameMatch = null;
        foreach (var element in groundings)
        {
            if (element is null)
            {
                continue;
            }

            var name = (element.Name ?? string.Empty).Trim();
            var help = element is GroundedElement grounded
                ? (grounded.HelpText ?? string.Empty).Trim()
                : string.Empty;
            var nameMatches =
                string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(help, targetName, StringComparison.OrdinalIgnoreCase);
            var nameContains =
                name.Contains(targetName, StringComparison.OrdinalIgnoreCase) ||
                help.Contains(targetName, StringComparison.OrdinalIgnoreCase);
            if (!nameMatches && !nameContains)
            {
                continue;
            }

            firstNameMatch ??= element;
            var controlType = (element.ControlType ?? string.Empty).Trim();
            if (wantedType.Length == 0 ||
                string.Equals(controlType, wantedType, StringComparison.OrdinalIgnoreCase) ||
                controlType.Contains(wantedType, StringComparison.OrdinalIgnoreCase) ||
                wantedType.Contains(controlType, StringComparison.OrdinalIgnoreCase))
            {
                return element;
            }
        }

        return firstNameMatch;
    }

    internal static string BuildLiveContext(
        string goal,
        CapturedFrame frame,
        IReadOnlyList<UIElement>? groundings,
        IReadOnlyList<TaggedElement>? tags,
        IReadOnlyList<string>? openWindows,
        IReadOnlyDictionary<string, string>? shortcuts = null,
        TaskContext? taskContext = null,
        AppApiSpec? appApi = null,
        string? windowTitle = null)
    {
        var elements = (groundings ?? Array.Empty<UIElement>())
            .Where(element => element is not null && IsLiveInteractiveElement(element))
            .Take(MaxLiveContextElements)
            .Select(element => FormatLiveElementLine(element, frame, prefix: string.Empty));

        var tagLines = BuildLiveTagTable(tags, frame);
        var isDesktop = frame.PngBytes is null or { Length: 0 };
        var visibleWindows = (openWindows ?? Array.Empty<string>())
            .Where(window =>
                !window.Contains("SplashDown", StringComparison.OrdinalIgnoreCase) &&
                !window.Contains("WindowsTerminal", StringComparison.OrdinalIgnoreCase) &&
                !window.Contains("Windows Terminal", StringComparison.OrdinalIgnoreCase))
            .Take(MaxOpenWindows)
            .ToArray();
        var windowLines = isDesktop
            ? $"Open windows: {(visibleWindows.Length > 0 ? string.Join(" | ", visibleWindows) : "none")}"
            : visibleWindows.Length > 0
                ? "Open windows (ProcessName: Title):\n" +
                  string.Join('\n', visibleWindows.Select(window => $"- {window}"))
                : "Open windows (ProcessName: Title):\n- none";
        var windowContext = isDesktop
            ? "Desktop state: no target window is open or capturable (empty desktop). " +
              "Launch or open the needed app to start; no window screenshot is attached yet."
            : $"{frame.ProcessName} size={frame.Width}x{frame.Height}";
        var shortcutLine = FormatShortcutsLine(frame.ProcessName, shortcuts);
        var shortcutSection = shortcutLine is null ? string.Empty : $"{shortcutLine}\n";
        var appApiLine = FormatAppApiLine(frame.ProcessName, appApi, windowTitle);
        var appApiSection = appApiLine is null ? string.Empty : $"{appApiLine}\n";
        var goalSteps = taskContext is null ? string.Empty : $"{taskContext.FormatChecklist()}\n";

        return $"Goal: {goal}\n" +
               $"Window context: {windowContext}\n" +
               goalSteps +
               shortcutSection +
               appApiSection +
               $"{windowLines}\n" +
               "Use focus_window(app) to switch to an open app instead of launching a duplicate.\n" +
               $"Numbered visual tags on the screenshot ([tag] id|label(help)|controlType[state] @zone):\n" +
               $"{string.Join('\n', tagLines)}\n" +
               $"Top UI elements:\n{string.Join('\n', elements)}";
    }

    internal static string[] BuildLiveTagTable(
        IReadOnlyList<TaggedElement>? tags,
        CapturedFrame? frame = null,
        IReadOnlySet<string>? newlyAppearedKeys = null)
    {
        if (tags is null || tags.Count == 0)
        {
            return Array.Empty<string>();
        }

        var visible = tags
            .Where(tagged => tagged?.Element is not null &&
                             IsLiveInteractiveElement(tagged.Element))
            .Take(MaxLiveTagTableItems)
            .ToList();
        if (visible.Count == 0)
        {
            return Array.Empty<string>();
        }

        var elements = visible.Select(tagged => tagged.Element).ToArray();
        var hasSidebarCluster = UiRegionClassifier.HasSidebarCluster(elements, frame);
        var grouped = new Dictionary<UiRegionKind, List<string>>
        {
            [UiRegionKind.ActiveMenuOrPopup] = [],
            [UiRegionKind.MainContent] = [],
            [UiRegionKind.Sidebar] = [],
            [UiRegionKind.TopBar] = []
        };

        foreach (var tagged in visible)
        {
            var region = UiRegionClassifier.Classify(
                tagged.Element,
                frame,
                hasSidebarCluster,
                newlyAppearedKeys);
            grouped[region].Add(FormatLiveElementLine(
                tagged.Element,
                frame,
                prefix: $"[{tagged.Tag}] "));
        }

        var lines = new List<string>();
        void AppendSection(UiRegionKind region, string header)
        {
            if (grouped[region].Count == 0)
            {
                return;
            }

            lines.Add(header);
            lines.AddRange(grouped[region]);
        }

        AppendSection(UiRegionKind.ActiveMenuOrPopup, "[Active Menu/Popup]");
        AppendSection(UiRegionKind.MainContent, "[Main Content]");
        AppendSection(UiRegionKind.Sidebar, "[Sidebar]");
        AppendSection(UiRegionKind.TopBar, "[Top Bar]");
        return lines.ToArray();
    }

    private static bool IsLiveInteractiveElement(UIElement element)
    {
        var controlType = element.ControlType;
        if (string.IsNullOrWhiteSpace(controlType))
        {
            return false;
        }

        return ContainsAnyHint(controlType, LiveTextInputHints) ||
               ContainsAnyHint(controlType, LiveInteractiveControlHints);
    }

    private static bool ContainsAnyHint(string value, string[] hints)
    {
        foreach (var hint in hints)
        {
            if (value.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatLiveElementLine(
        UIElement element,
        CapturedFrame? frame,
        string prefix)
    {
        var name = TruncateLiveText(element.Name, MaxLiveContextNameLength);
        var help = TruncateLiveText(GetElementHelpText(element), MaxLiveHelpTextLength);
        if (name.Length == 0 && help.Length > 0)
        {
            name = help;
        }

        var label = help.Length > 0 &&
                    !name.Contains(help, StringComparison.OrdinalIgnoreCase)
            ? (name.Length == 0 ? help : $"{name}({help})")
            : name;

        var state = TruncateLiveText(GetElementStateSummary(element), MaxLiveStateSummaryLength);
        var stateSuffix = state.Length > 0 ? $"[{state}]" : string.Empty;
        var zone = frame is null ? null : GetLiveZoneHint(element, frame);
        var zoneSuffix = zone is null ? string.Empty : $" @{zone}";

        return $"{prefix}{element.Id}|{label}|{element.ControlType}{stateSuffix}{zoneSuffix}";
    }

    private static string GetElementHelpText(UIElement element)
    {
        return element is GroundedElement grounded ? grounded.HelpText ?? string.Empty : string.Empty;
    }

    private static string GetElementStateSummary(UIElement element)
    {
        return element is GroundedElement grounded ? grounded.StateSummary ?? string.Empty : string.Empty;
    }

    private static string TruncateLiveText(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var compact = string.Join(
            ' ',
            text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= maxLength ? compact : compact[..maxLength].TrimEnd();
    }

    private static string? GetLiveZoneHint(UIElement element, CapturedFrame frame)
    {
        if (element.BoundingBox is not { } box || frame.Width <= 0 || frame.Height <= 0)
        {
            return null;
        }

        var isOcr = string.Equals(
            element.GetSource(),
            "ocr",
            StringComparison.OrdinalIgnoreCase);
        var originX = isOcr ? 0d : frame.X;
        var originY = isOcr ? 0d : frame.Y;
        var centerX = (box.X + (box.Width / 2d) - originX) / frame.Width;
        var centerY = (box.Y + (box.Height / 2d) - originY) / frame.Height;
        if (!double.IsFinite(centerX) || !double.IsFinite(centerY))
        {
            return null;
        }

        centerX = Math.Clamp(centerX, 0d, 1d);
        centerY = Math.Clamp(centerY, 0d, 1d);
        var horizontal = centerX < 0.34 ? "left" : centerX > 0.66 ? "right" : "center";
        var vertical = centerY < 0.34 ? "top" : centerY > 0.66 ? "bottom" : "middle";

        if (horizontal == "center" && vertical == "middle")
        {
            return "center";
        }

        if (horizontal == "center")
        {
            return vertical;
        }

        if (vertical == "middle")
        {
            return horizontal;
        }

        return $"{vertical}-{horizontal}";
    }

    private static readonly string[] ContinuationCues =
    [
        "now ",
        "next",
        "let me",
        "i'll ",
        "i will ",
        "opening",
        "switching",
        "going to",
        "then ",
        "moving to",
        "working on"
    ];

    private static readonly string[] CompletionIndicators =
    [
        "done",
        "finished",
        "completed",
        "all set",
        "i've written",
        "i have written",
        "i've typed",
        "i have typed",
        "stopped",
        "complete"
    ];

    /// <summary>
    /// True only when spoken/transcribed text is a completion claim. A
    /// continuation cue always wins: "I finished my search, now let me open
    /// Word" announces the next step, so the Judge must not be asked yet.
    /// </summary>
    private static bool LooksLikeCompletionSpeech(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim().ToLowerInvariant();
        if (ContinuationCues.Any(cue => trimmed.Contains(cue, StringComparison.Ordinal)))
        {
            return false;
        }

        return CompletionIndicators.Any(indicator =>
            trimmed.Contains(indicator, StringComparison.Ordinal));
    }

    private static bool IsFullscreenToggleIntent(ActionIntent intent)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (action is "click_coords" or "vision_click")
        {
            return true;
        }

        if (action != "key_combo")
        {
            return false;
        }

        var keys = (GetParameter(
                        intent.Parameters ?? new Dictionary<string, string>(),
                        "keys") ??
                    intent.Target ??
                    string.Empty)
            .Trim()
            .ToLowerInvariant();
        return keys is "f11" or "f" or "escape" or "esc";
    }

    private static bool MentionsFullscreen(string? goal)
    {
        return goal is not null &&
               (goal.Contains("full screen", StringComparison.OrdinalIgnoreCase) ||
                goal.Contains("fullscreen", StringComparison.OrdinalIgnoreCase));
    }

    private static bool FrameLooksResized(string? verificationError)
    {
        return verificationError is not null &&
               (verificationError.Contains("frames differ in size", StringComparison.OrdinalIgnoreCase) ||
                verificationError.Contains("unverified-inconclusive", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryResolveTaggedElement(
        IReadOnlyList<TaggedElement>? tags,
        int tag,
        out UIElement? element,
        out string error)
    {
        element = null;
        var tagged = tags?.FirstOrDefault(item => item is not null && item.Tag == tag);
        if (tagged?.Element is null)
        {
            error = $"Unknown visual tag [{tag}]. Use a visible [tag] from the latest screenshot.";
            return false;
        }

        element = tagged.Element;
        error = string.Empty;
        return true;
    }

    private static bool TryResolveTaggedCenter(
        IReadOnlyList<TaggedElement>? tags,
        CapturedFrame frame,
        int tag,
        out double normalizedX,
        out double normalizedY,
        out string error)
    {
        normalizedX = 0;
        normalizedY = 0;

        var tagged = tags?.FirstOrDefault(item => item is not null && item.Tag == tag);
        if (tagged?.Element?.BoundingBox is null)
        {
            error = $"Unknown visual tag [{tag}]. Use a visible [tag] from the latest screenshot.";
            return false;
        }

        return TryResolveElementCenter(
            tagged.Element,
            frame,
            out normalizedX,
            out normalizedY,
            out error);
    }

    private static bool TryResolveElementCenter(
        UIElement element,
        CapturedFrame frame,
        out double normalizedX,
        out double normalizedY,
        out string error)
    {
        normalizedX = 0;
        normalizedY = 0;
        if (element?.BoundingBox is not { } box)
        {
            error = "The element has no bounds.";
            return false;
        }

        if (frame.Width <= 0 || frame.Height <= 0)
        {
            error = "No captured window bounds are available for the visual tag.";
            return false;
        }

        // UIA boxes are screen physical pixels; OCR boxes are frame-local.
        var isOcr = string.Equals(
            element.GetSource(),
            "ocr",
            StringComparison.OrdinalIgnoreCase);
        var originX = isOcr ? 0d : frame.X;
        var originY = isOcr ? 0d : frame.Y;
        var centerX = box.X + (box.Width / 2d) - originX;
        var centerY = box.Y + (box.Height / 2d) - originY;
        if (!double.IsFinite(centerX) || !double.IsFinite(centerY))
        {
            error = "The visual tag bounds are not finite.";
            return false;
        }

        normalizedX = Math.Clamp(centerX / frame.Width, 0d, 1d);
        normalizedY = Math.Clamp(centerY / frame.Height, 0d, 1d);
        error = string.Empty;
        return true;
    }

    private static ActionIntent BuildClickElementIntent(string elementId, int clickCount = 1)
    {
        var parameters = new Dictionary<string, string>();
        if (clickCount > 1)
        {
            parameters["count"] = clickCount.ToString(CultureInfo.InvariantCulture);
        }

        return new ActionIntent
        {
            ActionType = "click_element",
            Target = elementId,
            Parameters = parameters
        };
    }

    private static ActionIntent BuildHoverElementIntent(string elementId)
    {
        return new ActionIntent
        {
            ActionType = "hover",
            Target = elementId,
            Parameters = new Dictionary<string, string>()
        };
    }

    private static ActionIntent BuildHoverCoordsIntent(
        double normalizedX,
        double normalizedY)
    {
        return new ActionIntent
        {
            ActionType = "hover",
            Target = string.Empty,
            Parameters = new Dictionary<string, string>
            {
                ["x"] = normalizedX.ToString("R", CultureInfo.InvariantCulture),
                ["y"] = normalizedY.ToString("R", CultureInfo.InvariantCulture)
            }
        };
    }

    private static ActionIntent BuildClickCoordsIntent(
        double normalizedX,
        double normalizedY,
        int clickCount = 1)
    {
        var parameters = new Dictionary<string, string>
        {
            ["x"] = normalizedX.ToString("R", CultureInfo.InvariantCulture),
            ["y"] = normalizedY.ToString("R", CultureInfo.InvariantCulture)
        };
        if (clickCount > 1)
        {
            parameters["count"] = clickCount.ToString(CultureInfo.InvariantCulture);
        }

        return new ActionIntent
        {
            ActionType = "click_coords",
            Target = string.Empty,
            Parameters = parameters
        };
    }

    /// <summary>
    /// Snaps a normalized click that landed in whitespace just outside exactly
    /// one interactive control to that control's center. Clicks that are
    /// already inside any interactive control or text/document field are left
    /// untouched.
    /// </summary>
    private ActionIntent TrySnapWhitespaceClickCoords(
        ActionIntent intent,
        CapturedFrame? frame,
        IReadOnlyList<UIElement>? groundings)
    {
        if (frame is null ||
            groundings is null ||
            groundings.Count == 0 ||
            frame.Width <= 0 ||
            frame.Height <= 0 ||
            !string.Equals(
                intent.ActionType?.Trim(),
                "click_coords",
                StringComparison.OrdinalIgnoreCase))
        {
            return intent;
        }

        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        if (!double.TryParse(
                GetParameter(parameters, "x"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var normalizedX) ||
            !double.TryParse(
                GetParameter(parameters, "y"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var normalizedY) ||
            !double.IsFinite(normalizedX) ||
            !double.IsFinite(normalizedY) ||
            normalizedX < 0 ||
            normalizedX > 1 ||
            normalizedY < 0 ||
            normalizedY > 1)
        {
            return intent;
        }

        var pixelX = normalizedX * frame.Width;
        var pixelY = normalizedY * frame.Height;
        UIElement? snapTarget = null;
        var snapTargets = 0;

        foreach (var element in groundings)
        {
            if (element?.BoundingBox is not { } box ||
                !double.IsFinite(box.X) ||
                !double.IsFinite(box.Y) ||
                !double.IsFinite(box.Width) ||
                !double.IsFinite(box.Height) ||
                box.Width <= 0 ||
                box.Height <= 0)
            {
                continue;
            }

            var isOcr = string.Equals(
                element.GetSource(),
                "ocr",
                StringComparison.OrdinalIgnoreCase);
            var left = isOcr ? box.X : box.X - frame.X;
            var top = isOcr ? box.Y : box.Y - frame.Y;
            var right = left + box.Width;
            var bottom = top + box.Height;
            if (!double.IsFinite(left) ||
                !double.IsFinite(top) ||
                !double.IsFinite(right) ||
                !double.IsFinite(bottom))
            {
                continue;
            }

            var controlType = element.ControlType;
            if (ContainsAnyHint(controlType, ClickSnapInsideHints) &&
                pixelX >= left &&
                pixelX <= right &&
                pixelY >= top &&
                pixelY <= bottom)
            {
                return intent;
            }

            if (!ContainsAnyHint(controlType, ClickSnapTargetHints) ||
                ContainsAnyHint(controlType, ClickSnapExcludedContainerHints))
            {
                continue;
            }

            var dx = pixelX < left ? left - pixelX : pixelX > right ? pixelX - right : 0d;
            var dy = pixelY < top ? top - pixelY : pixelY > bottom ? pixelY - bottom : 0d;
            var distance = Math.Sqrt((dx * dx) + (dy * dy));
            if (distance > WhitespaceClickSnapRadiusPixels)
            {
                continue;
            }

            snapTargets++;
            snapTarget = element;
            if (snapTargets > 1)
            {
                return intent;
            }
        }

        if (snapTargets != 1 || snapTarget?.BoundingBox is not { } targetBox)
        {
            return intent;
        }

        var targetIsOcr = string.Equals(
            snapTarget.GetSource(),
            "ocr",
            StringComparison.OrdinalIgnoreCase);
        var targetLeft = targetIsOcr ? targetBox.X : targetBox.X - frame.X;
        var targetTop = targetIsOcr ? targetBox.Y : targetBox.Y - frame.Y;
        var snappedX = Math.Clamp(
            (targetLeft + (targetBox.Width / 2d)) / frame.Width,
            0d,
            1d);
        var snappedY = Math.Clamp(
            (targetTop + (targetBox.Height / 2d)) / frame.Height,
            0d,
            1d);
        if (!double.IsFinite(snappedX) || !double.IsFinite(snappedY))
        {
            return intent;
        }

        var updatedParameters = new Dictionary<string, string>(
            parameters,
            StringComparer.Ordinal)
        {
            ["x"] = snappedX.ToString("R", CultureInfo.InvariantCulture),
            ["y"] = snappedY.ToString("R", CultureInfo.InvariantCulture)
        };
        _runLog?.Log(
            "live",
            $"click-snap from=({normalizedX:0.####},{normalizedY:0.####}) " +
            $"to=({snappedX:0.####},{snappedY:0.####}) " +
            $"target={snapTarget.ControlType}");
        return intent with { Parameters = updatedParameters };
    }

    private static void AppendLiveText(StringBuilder transcript, LiveServerContentEvent content)
    {
        if (!string.IsNullOrEmpty(content.OutputTranscript))
        {
            transcript.Append(content.OutputTranscript);
        }
        else if (!string.IsNullOrEmpty(content.Text))
        {
            transcript.Append(content.Text);
        }
    }

    private static async Task SendLiveFrameAsync(
        ILiveSession session,
        byte[] imageBytes,
        string mimeType,
        CancellationToken ct)
    {
        var (bytes, actualMime) = await ScreenshotCompressor
            .CompressIfNeededAsync(
                imageBytes,
                mimeType,
                ScreenshotCompressor.LiveThresholdBytes)
            .ConfigureAwait(false);
        await session.SendImageFrameAsync(bytes, actualMime, ct).ConfigureAwait(false);
    }

    private enum RestCompletionDecision
    {
        Allow,
        ContinuePlanning,
        Terminate
    }

    private async Task ProcessRestGoalAsync(
        string goal,
        CancellationToken ct,
        List<string>? existingHistory = null,
        IntPtr initialTargetHwnd = default)
    {
        var history = existingHistory ?? new List<string>();
        var targetHwnd = initialTargetHwnd;
        CapturedFrame? initialFrame = null;
        var taskContext = TaskContext.Create(
            goal,
            initialTargetHwnd,
            FindOpenWindowByHwnd(initialTargetHwnd)?.ProcessName);
        var restFailures = 0;
        var rescueAttempted = false;
        var failureReasons = new List<string>();
        var restHadFailure = false;
        var restAnyVerifiedSuccess = false;
        var milestoneFrames = new List<JudgeEvidenceFrame>();
        // Repeat detection matches the normalized action signature (including
        // key combo keys, scroll direction/coords, and click coords) in
        // `history`; the Judge gets the richer entries.
        var judgeHistory = new List<string>(history);
        string? lastActionSignature = null;

        void RememberRestMilestone(IntPtr oldHwnd, IntPtr newHwnd, CapturedFrame? frame)
        {
            if (oldHwnd == IntPtr.Zero ||
                oldHwnd == newHwnd ||
                frame?.PngBytes is not { Length: >= MinUsableTargetCaptureBytes } bytes)
            {
                return;
            }

            var label = string.IsNullOrWhiteSpace(frame.ProcessName)
                ? $"0x{oldHwnd.ToInt64():X}"
                : frame.ProcessName;
            milestoneFrames.RemoveAll(milestone =>
                string.Equals(milestone.Label, label, StringComparison.OrdinalIgnoreCase));
            milestoneFrames.Add(new JudgeEvidenceFrame(label, bytes));
            while (milestoneFrames.Count > 2)
            {
                milestoneFrames.RemoveAt(0);
            }
        }

        async Task<RestCompletionDecision> DecideRestCompletionAsync(
            CapturedFrame afterFrame,
            int step,
            CancellationToken token,
            string? assistantAnswer = null)
        {
            if (_judge is null)
            {
                return RestCompletionDecision.Allow;
            }

            GoalJudgment judgment;
            try
            {
                judgment = await _judge
                    .VerifyGoalAsync(
                        goal,
                        initialFrame ?? afterFrame,
                        afterFrame,
                        judgeHistory,
                        milestoneFrames,
                        token,
                        assistantAnswer: assistantAnswer)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _runLog?.LogException("judge", ex, "phase=rest-verify-goal");
                judgment = new GoalJudgment(
                    false,
                    0d,
                    0d,
                    ex.Message,
                    WasEvaluated: false);
            }

            _runLog?.Log(
                "judge",
                $"phase=rest-verify-goal evaluated={judgment.WasEvaluated} " +
                $"achieved={judgment.Achieved} " +
                $"probability={judgment.Probability:0.###}");

            if (!judgment.WasEvaluated)
            {
                if (!restHadFailure || restAnyVerifiedSuccess)
                {
                    return RestCompletionDecision.Allow;
                }

                _runLog?.Log(
                    "judge",
                    "rest completion unverified after failures; continuing planning");
                if (step < MaxSteps)
                {
                    history.Add("Judge check: goal not yet visibly achieved");
                    return RestCompletionDecision.ContinuePlanning;
                }

                var unverified = StatusNarrator.For(StatusPhase.VerifyFailed);
                _runLog?.Log("result", "status=judge-unavailable kind=verify-failed");
                RaiseStatus(unverified);
                _hudAdapter.SetIdle(unverified);
                return RestCompletionDecision.Terminate;
            }

            if (judgment.Achieved)
            {
                return RestCompletionDecision.Allow;
            }

            if (step < MaxSteps)
            {
                _runLog?.Log("judge", "rest completion rejected; continuing planning");
                history.Add("Judge check: goal not yet visibly achieved");
                return RestCompletionDecision.ContinuePlanning;
            }

            var verifyFailed = StatusNarrator.For(StatusPhase.VerifyFailed);
            _runLog?.Log("result", "status=judge-rejected kind=verify-failed");
            RaiseStatus(verifyFailed);
            _hudAdapter.SetIdle(verifyFailed);
            return RestCompletionDecision.Terminate;
        }

        // A clean empty plan after completed steps is a completion signal,
        // not a crash: let the Judge look at the screen. Returns true when
        // the goal is finished (caller returns), false to keep planning.
        // Callers only use this when history.Count > 0; with no completed
        // steps the existing EmptyPlan terminal behavior stands.
        async Task<bool> HandleEmptyIntentsAsync(
            CapturedFrame currentFrame,
            IReadOnlyList<UIElement>? currentGroundings,
            int currentStep,
            CancellationToken token)
        {
            var decision = await DecideRestCompletionAsync(currentFrame, currentStep, token)
                .ConfigureAwait(false);
            if (decision == RestCompletionDecision.Terminate)
            {
                return true;
            }

            if (decision == RestCompletionDecision.Allow)
            {
                _hudAdapter.ShowResult("Done.");
                _runLog?.Log("result", "status=completed reason=empty-intents");
                var done = StatusNarrator.For(StatusPhase.Success);
                RaiseStatus(done);
                _hudAdapter.SetIdle(done);
                return true;
            }

            restFailures++;
            restHadFailure = true;
            var emptyReason =
                "Planner returned no intents but the goal is not visibly achieved — try a concrete next action or a different control.";
            failureReasons.Add(emptyReason);
            history.Add(emptyReason);

            if (_rescuePlanner is { IsAvailable: true })
            {
                if (restFailures >= 2 && !rescueAttempted)
                {
                    rescueAttempted = true;
                    var rescued = await TryRunRescueAsync(
                            goal,
                            history,
                            failureReasons,
                            currentFrame,
                            currentGroundings,
                            targetHwnd,
                            token)
                        .ConfigureAwait(false);
                    if (rescued)
                    {
                        restAnyVerifiedSuccess = true;
                    }

                    return false;
                }

                if (rescueAttempted && restFailures >= 3)
                {
                    var verifyFailed = StatusNarrator.For(StatusPhase.VerifyFailed);
                    _runLog?.Log(
                        "result",
                        "status=empty-intents kind=verify-failed");
                    RaiseStatus(verifyFailed);
                    _hudAdapter.SetIdle(verifyFailed);
                    return true;
                }

                _runLog?.Log(
                    "rescue",
                    $"empty-intents-failure={restFailures} continuing before rescue");
                return false;
            }

            if (restFailures >= 3)
            {
                var verifyFailed = StatusNarrator.For(StatusPhase.VerifyFailed);
                _runLog?.Log(
                    "result",
                    "status=empty-intents kind=verify-failed");
                RaiseStatus(verifyFailed);
                _hudAdapter.SetIdle(verifyFailed);
                return true;
            }

            return false;
        }

        for (var step = 1; step <= MaxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            _runLog?.Log("step", $"{step} begin history={history.Count}");

            var looking = StatusNarrator.For(StatusPhase.Capture);
            _hudAdapter.SetRunning(looking);
            RaiseStatus(looking);
            var (captured, hwnd) = CaptureTargetWindow(targetHwnd);
            LogCapture("plan", captured, hwnd);
            if (captured is null)
            {
                if (!CanStartWithoutWindow(goal))
                {
                    var cannotSee = StatusNarrator.For(StatusPhase.CannotSeeWindow);
                    _runLog?.Log("result", "status=cannot-see-window");
                    RaiseStatus(cannotSee);
                    _hudAdapter.SetIdle(cannotSee);
                    return;
                }

                captured = EmptyFrame();
                hwnd = IntPtr.Zero;
                _runLog?.Log(
                    "capture",
                    $"source=rest-desktop startable=true goal=\"{Truncate(goal, 120)}\"");
            }

            initialFrame ??= captured;
            targetHwnd = hwnd;
            if (taskContext.PinnedHwnd == IntPtr.Zero && hwnd != IntPtr.Zero)
            {
                taskContext.PinnedHwnd = hwnd;
                taskContext.PinnedProcessName = FindOpenWindowByHwnd(hwnd)?.ProcessName ?? captured.ProcessName;
            }
            var groundCopy = StatusNarrator.For(StatusPhase.Ground);
            _hudAdapter.SetRunning(groundCopy);
            RaiseStatus(groundCopy);
            var groundings = await GroundOrEmptyAsync(captured, ct, hwnd).ConfigureAwait(false);
            _runLog?.Log("ground", $"elements={groundings?.Count ?? 0}");
            ct.ThrowIfCancellationRequested();

            // REST planners also get a Set-of-Marks annotated screenshot so
            // their element ids and visible tags stay in sync.
            var annotatedPlanning = await SetOfMarksAnnotator
                .AnnotateToJpegAsync(captured, groundings, goal, ct)
                .ConfigureAwait(false);
            var planningFrame = captured with { PngBytes = annotatedPlanning.PngBytes };

            var thinking = StatusNarrator.For(StatusPhase.Plan);
            _hudAdapter.SetRunning(thinking);
            RaiseStatus(thinking);
            var planned = await PlanWithBoundedRetryAsync(
                    goal,
                    groundings,
                    planningFrame,
                    history,
                    restFailures,
                    ct)
                .ConfigureAwait(false);
            if (planned is null)
            {
                var transient = StatusNarrator.For(StatusPhase.TransientFailure);
                _runLog?.Log("result", "status=transient-failure");
                RaiseStatus(transient);
                _hudAdapter.SetIdle(transient);
                return;
            }

            if (planned.FailurePhase is { } failurePhase)
            {
                if (failurePhase == StatusPhase.EmptyPlan && history.Count > 0)
                {
                    if (await HandleEmptyIntentsAsync(captured, groundings, step, ct)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                var reason = failurePhase == StatusPhase.EmptyPlan
                    ? "empty-intents"
                    : "providers-busy";
                _runLog?.Log("result", $"status={reason} phase={failurePhase}");
                var failureCopy = StatusNarrator.For(failurePhase);
                RaiseStatus(failureCopy);
                _hudAdapter.SetIdle(failureCopy);
                return;
            }

            if (TryGetCompletionMessage(planned, out var completion))
            {
                var assistantAnswer = PlannerText.IsAnswer(completion) ? completion : null;
                var decision = await DecideRestCompletionAsync(
                        captured,
                        step,
                        ct,
                        assistantAnswer)
                    .ConfigureAwait(false);
                if (decision == RestCompletionDecision.ContinuePlanning)
                {
                    continue;
                }

                if (decision == RestCompletionDecision.Terminate)
                {
                    return;
                }

                var answer = assistantAnswer ?? "Done.";
                _hudAdapter.ShowResult(answer);
                _runLog?.Log("result", "status=completed");
                var done = StatusNarrator.For(StatusPhase.Success);
                RaiseStatus(done);
                _hudAdapter.SetIdle(done);
                return;
            }

            if (planned.Intents.Count == 0 && history.Count > 0)
            {
                if (await HandleEmptyIntentsAsync(captured, groundings, step, ct)
                        .ConfigureAwait(false))
                {
                    return;
                }

                continue;
            }

            if (planned.Intents.Count == 0)
            {
                var empty = StatusNarrator.For(StatusPhase.EmptyPlan);
                _runLog?.Log("result", "status=empty-intents");
                RaiseStatus(empty);
                _hudAdapter.SetIdle(empty);
                return;
            }

            var batch = planned.Intents
                .Where(intent => intent is not null)
                .Take(MaxRestBatchSteps)
                .ToList();
            if (batch.Count == 0)
            {
                var empty = StatusNarrator.For(StatusPhase.EmptyPlan);
                _runLog?.Log("result", "status=empty-intents");
                RaiseStatus(empty);
                _hudAdapter.SetIdle(empty);
                return;
            }

            var stepCopy = $"Working on it… step {step}";
            _hudAdapter.SetRunning(stepCopy);
            RaiseStatus(stepCopy);

            var executed = 0;
            var judgeWantsReplan = false;
            var batchFrame = captured;
            IReadOnlyList<UIElement>? batchGroundings = groundings;
            for (var index = 0; index < batch.Count; index++)
            {
                var intent = batch[index];

                // Re-capture immediately before every sequential step after the
                // first one, which already uses the planning screenshot.
                if (index > 0)
                {
                    var (nextFrame, nextHwnd) = CaptureTargetWindow(targetHwnd);
                    LogCapture("step", nextFrame, nextHwnd);
                    if (nextFrame is null)
                    {
                        if (!CanStartWithoutWindow(goal))
                        {
                            var cannotSee = StatusNarrator.For(StatusPhase.CannotSeeWindow);
                            _runLog?.Log("result", "status=cannot-see-window mid-batch");
                            RaiseStatus(cannotSee);
                            _hudAdapter.SetIdle(cannotSee);
                            return;
                        }

                        nextFrame = EmptyFrame();
                        nextHwnd = IntPtr.Zero;
                    }

                    RememberRestMilestone(targetHwnd, nextHwnd, batchFrame);
                    targetHwnd = nextHwnd;
                    batchFrame = nextFrame;
                    batchGroundings = await GroundOrEmptyAsync(batchFrame, ct, nextHwnd)
                        .ConfigureAwait(false);
                    _runLog?.Log(
                        "ground",
                        $"elements={batchGroundings?.Count ?? 0} batch-step={index + 1}");
                }

                var signature = BuildRestHistorySignature(intent);
                var consecutiveOnly = IsConsecutiveOnlyRestRepeat(intent);
                var isRepeat = consecutiveOnly
                    ? string.Equals(signature, lastActionSignature, StringComparison.OrdinalIgnoreCase)
                    : history.Contains(signature, StringComparer.OrdinalIgnoreCase);
                if (isRepeat)
                {
                    // The model repeated a completed action: the previous step
                    // already succeeded, so treat the goal as finished unless
                    // the visual Judge still sees unfinished work.
                    _runLog?.Log("step", $"{step} repeat {signature}; stopping");
                    var decision = await DecideRestCompletionAsync(batchFrame, step, ct)
                        .ConfigureAwait(false);
                    if (decision == RestCompletionDecision.ContinuePlanning)
                    {
                        restFailures++;
                        restHadFailure = true;
                        var repeatReason =
                            $"Repeated action '{signature}' did not finish the goal — try a DIFFERENT control, scroll down, or use click_coords.";
                        failureReasons.Add(repeatReason);
                        history.Add(repeatReason);

                        if (_rescuePlanner is { IsAvailable: true })
                        {
                            if (restFailures >= 2 && !rescueAttempted)
                            {
                                rescueAttempted = true;
                                var rescued = await TryRunRescueAsync(
                                        goal,
                                        history,
                                        failureReasons,
                                        batchFrame,
                                        batchGroundings,
                                        targetHwnd,
                                        ct)
                                    .ConfigureAwait(false);
                                if (rescued)
                                {
                                    restAnyVerifiedSuccess = true;
                                    judgeWantsReplan = true;
                                    break;
                                }
                            }
                            else if (rescueAttempted && restFailures >= 3)
                            {
                                var verifyFailed = StatusNarrator.For(StatusPhase.VerifyFailed);
                                _runLog?.Log(
                                    "result",
                                    "status=repeat-failure kind=verify-failed");
                                RaiseStatus(verifyFailed);
                                _hudAdapter.SetIdle(verifyFailed);
                                return;
                            }
                            else
                            {
                                _runLog?.Log(
                                    "rescue",
                                    $"repeat-failure={restFailures} continuing before rescue");
                                judgeWantsReplan = true;
                                break;
                            }
                        }
                        else if (restFailures >= 3)
                        {
                            var verifyFailed = StatusNarrator.For(StatusPhase.VerifyFailed);
                            _runLog?.Log(
                                "result",
                                "status=repeat-failure kind=verify-failed");
                            RaiseStatus(verifyFailed);
                            _hudAdapter.SetIdle(verifyFailed);
                            return;
                        }

                        judgeWantsReplan = true;
                        break;
                    }

                    if (decision == RestCompletionDecision.Terminate)
                    {
                        return;
                    }

                    var done = StatusNarrator.For(StatusPhase.Success);
                    RaiseStatus(done);
                    _hudAdapter.SetIdle(done);
                    return;
                }

                var receipt = await ProcessIntentAsync(
                        intent,
                        batchFrame,
                        targetHwnd,
                        batchGroundings,
                        ct,
                        goal,
                        taskContext: taskContext)
                    .ConfigureAwait(false);
                if (receipt is null)
                {
                    var transient = StatusNarrator.For(StatusPhase.TransientFailure);
                    _runLog?.Log("result", "status=transient-failure");
                    RaiseStatus(transient);
                    _hudAdapter.SetIdle(transient);
                    return;
                }

                RecordReceipt(receipt);
                if (receipt.Status != ActionStatus.Success || !receipt.Verified)
                {
                    restFailures++;
                    restHadFailure = true;
                    failureReasons.Add(
                        $"{intent.ActionType} {intent.Target}: " +
                        $"{receipt.Error ?? receipt.Status.ToString()}");

                    if (_rescuePlanner is { IsAvailable: true })
                    {
                        if (restFailures >= 2 && !rescueAttempted)
                        {
                            rescueAttempted = true;
                            var rescued = await TryRunRescueAsync(
                                    goal,
                                    history,
                                    failureReasons,
                                    batchFrame,
                                    batchGroundings,
                                    targetHwnd,
                                    ct)
                                .ConfigureAwait(false);
                            if (rescued)
                            {
                                restAnyVerifiedSuccess = true;
                                judgeWantsReplan = true;
                                break;
                            }
                        }
                        else if (restFailures < 2)
                        {
                            _runLog?.Log(
                                "rescue",
                                $"failure={restFailures} continuing before rescue");
                            judgeWantsReplan = true;
                            break;
                        }
                    }

                    var friendly = receipt.Blocked
                        ? StatusNarrator.For(StatusPhase.Blocked)
                        : IsCancellation(receipt)
                            ? StatusNarrator.For(StatusPhase.Stopped)
                            : receipt.Status != ActionStatus.Success
                                ? StatusNarrator.For(StatusPhase.ExecuteFailed)
                                : StatusNarrator.For(StatusPhase.VerifyFailed);
                    var kind = receipt.Status != ActionStatus.Success
                        ? "execute-failed"
                        : "verify-failed";
                    _runLog?.Log(
                        "result",
                        $"status=receipt-failure kind={kind} friendly=\"{friendly}\"");
                    RaiseStatus(friendly);
                    _hudAdapter.SetIdle(friendly);
                    return;
                }

                if (IsSystemPower(intent))
                {
                    _hudAdapter.ShowResult("Done.");
                    _runLog?.Log("result", "status=success reason=system-power");
                    var powerDone = StatusNarrator.For(StatusPhase.Success);
                    RaiseStatus(powerDone);
                    _hudAdapter.SetIdle(powerDone);
                    return;
                }

                if (IsFocusWindowIntent(intent) && taskContext.PinnedHwnd != IntPtr.Zero)
                {
                    if (targetHwnd != taskContext.PinnedHwnd)
                    {
                        RememberRestMilestone(targetHwnd, taskContext.PinnedHwnd, batchFrame);
                    }

                    targetHwnd = taskContext.PinnedHwnd;
                }

                var closeLabel = ResolveTargetName(intent, batchGroundings);
                var closeIntent =
                    IsCloseWindowIntent(intent, closeLabel, policy: null) ||
                    IsTopRightCloseClick(intent, batchFrame) ||
                    string.Equals(receipt.Error, TargetWindowClosedMessage, StringComparison.Ordinal);
                if (closeIntent &&
                    GoalRequestsWindowClose(goal) &&
                    IsTargetWindowGone(targetHwnd) &&
                    (!HasOtherUsableWindow(targetHwnd) || !IsMultiStepGoal(goal)))
                {
                    _hudAdapter.ShowResult("Done.");
                    _runLog?.Log("result", "status=success reason=window-closed");
                    var closedDone = StatusNarrator.For(StatusPhase.Success);
                    RaiseStatus(closedDone);
                    _hudAdapter.SetIdle(closedDone);
                    return;
                }

                restFailures = 0;
                if (MaySwitchTargetWindow(intent) && receipt.Status == ActionStatus.Success)
                {
                    var (retargetedFrame, newHwnd) = CaptureTargetWindow(IntPtr.Zero);
                    if (newHwnd != IntPtr.Zero &&
                        IsUsableTargetFrame(retargetedFrame) &&
                        (AlwaysRetargetsAfterAction(intent) || newHwnd != targetHwnd))
                    {
                        _runLog?.Log(
                            "window",
                            $"retarget action={intent.ActionType} " +
                            $"from=0x{targetHwnd.ToInt64():X} to=0x{newHwnd.ToInt64():X}");
                        RememberRestMilestone(targetHwnd, newHwnd, batchFrame);
                        targetHwnd = newHwnd;
                    }
                }

                if (receipt.Status == ActionStatus.Success && receipt.Verified)
                {
                    restAnyVerifiedSuccess = true;
                }

                history.Add(signature);
                lastActionSignature = signature;
                judgeHistory.Add(
                    DescribeHistoryEntry(intent, receipt, batchFrame, batchGroundings));
                executed++;
                _runLog?.Log(
                    "step",
                    $"{step} action={intent.ActionType} target={intent.Target} " +
                    $"verified={receipt.Verified}");
            }

            if (judgeWantsReplan)
            {
                continue;
            }

            if (executed == 0)
            {
                var empty = StatusNarrator.For(StatusPhase.EmptyPlan);
                RaiseStatus(empty);
                _hudAdapter.SetIdle(empty);
                return;
            }

            if (_planner is not IDetailedCloudPlanner)
            {
                // Legacy single-shot planners have no way to describe the next
                // step, so do not loop them unless the Judge asks for more work.
                var afterBatch = batchFrame;
                if (_judge is not null)
                {
                    var (freshAfter, freshHwnd) = CaptureTargetWindow(targetHwnd);
                    if (freshHwnd != IntPtr.Zero)
                    {
                        targetHwnd = freshHwnd;
                    }

                    if (freshAfter is not null)
                    {
                        afterBatch = freshAfter;
                    }
                }

                var decision = await DecideRestCompletionAsync(afterBatch, step, ct)
                    .ConfigureAwait(false);
                if (decision == RestCompletionDecision.ContinuePlanning)
                {
                    continue;
                }

                if (decision == RestCompletionDecision.Terminate)
                {
                    return;
                }

                var done = StatusNarrator.For(StatusPhase.Success);
                _runLog?.Log("result", "status=success");
                RaiseStatus(done);
                _hudAdapter.SetIdle(done);
                return;
            }
        }

        _runLog?.Log("result", $"status=step-limit steps={MaxSteps}");
        var limit = StatusNarrator.For(StatusPhase.StepLimit);
        RaiseStatus(limit);
        _hudAdapter.SetIdle(limit);
    }

    /// <summary>
    /// One rescue attempt per goal after two Doer failures. The Hydrogen
    /// planner gets a fresh annotated frame, grounding, history and failure
    /// reasons; its intents still flow through SafetyPolicy -> executor ->
    /// settle -> verification before the Judge re-checks completion.
    /// </summary>
    private async Task<bool> TryRunRescueAsync(
        string goal,
        List<string> history,
        List<string> failureReasons,
        CapturedFrame frame,
        IReadOnlyList<UIElement>? grounding,
        IntPtr targetHwnd,
        CancellationToken ct)
    {
        if (_rescuePlanner is null)
        {
            return false;
        }

        var (fresh, hwnd) = CaptureTargetWindow(targetHwnd);
        if (hwnd != IntPtr.Zero)
        {
            targetHwnd = hwnd;
        }

        var rescueFrame = fresh ?? frame;
        var rescueGrounding = await GroundOrEmptyAsync(
                rescueFrame,
                ct,
                hwnd != IntPtr.Zero ? hwnd : targetHwnd)
            .ConfigureAwait(false);
        var annotated = await SetOfMarksAnnotator
            .AnnotateToJpegAsync(rescueFrame, rescueGrounding, goal, ct)
            .ConfigureAwait(false);

        _runLog?.Log("rescue", "invoking gemini-4-hydrogen after failures=2");

        PlannerResponse response;
        try
        {
            response = await _rescuePlanner
                .PlanRescueAsync(
                    new RescueRequest(
                        goal,
                        rescueGrounding,
                        annotated.PngBytes,
                        history.ToArray(),
                        failureReasons.ToArray()),
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _runLog?.LogException("rescue", ex, "phase=plan");
            return false;
        }

        if (response is null || response.Intents.Count == 0)
        {
            _runLog?.Log("rescue", "no intents returned");
            return false;
        }

        var executed = 0;
        foreach (var intent in response.Intents.Take(MaxRestBatchSteps))
        {
            if (intent is null)
            {
                continue;
            }

            if (IsCompletionAction(intent.ActionType))
            {
                break;
            }

            var receipt = await ProcessIntentAsync(
                    intent,
                    rescueFrame,
                    hwnd,
                    rescueGrounding,
                    ct,
                    goal)
                .ConfigureAwait(false);
            if (receipt is null)
            {
                return false;
            }

            RecordReceipt(receipt);
            history.Add(BuildRestHistorySignature(intent));
            if (receipt.Status != ActionStatus.Success || !receipt.Verified)
            {
                _runLog?.Log(
                    "rescue",
                    $"intent action={intent.ActionType} target={intent.Target} status={receipt.Status} verified={receipt.Verified}");
                return false;
            }

            executed++;
        }

        _runLog?.Log("rescue", $"executed={executed}");
        return executed > 0;
    }

    private static bool TryGetCompletionMessage(PlanOutcome outcome, out string message)
    {
        message = string.Empty;
        if (outcome.AnswerText is { } answer)
        {
            message = answer;
            return true;
        }

        var completion = outcome.Intents.FirstOrDefault(intent =>
            intent is not null && IsCompletionAction(intent.ActionType));
        if (completion is null)
        {
            return false;
        }

        var parameters = completion.Parameters ?? new Dictionary<string, string>();
        message = FirstNonEmpty(
                GetParameter(parameters, "text"),
                GetParameter(parameters, "message"),
                GetParameter(parameters, "value"),
                completion.Target) ??
            "Done.";
        return true;
    }

    private static bool IsCompletionAction(string? actionType)
    {
        var normalized = actionType?.Trim().ToLowerInvariant();
        return normalized is
            "reply" or "answer" or "respond" or "message" or
            "done" or "complete" or "completed" or "finish" or "finished";
    }

    private static string? GetSearchEngineOpenUrl(ActionIntent intent)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action is not ("open_url" or "web_search"))
        {
            return null;
        }

        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        var url = GetParameter(parameters, "url") ?? intent.Target;
        return IsSearchEngineUrl(url) ? url!.Trim() : null;
    }

    private static string NormalizeSearchQueryKey(string searchUrl)
    {
        if (!Uri.TryCreate(searchUrl, UriKind.Absolute, out var uri))
        {
            return searchUrl.Trim().ToLowerInvariant();
        }

        var queryValue = string.Empty;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(pieces[0].Replace('+', ' '));
            if (!string.Equals(key, "q", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(key, "p", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            queryValue = pieces.Length > 1
                ? Uri.UnescapeDataString(pieces[1].Replace('+', ' '))
                : string.Empty;
            break;
        }

        var normalizedQuery = string.Join(' ', queryValue.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries)).Trim().ToLowerInvariant();
        var normalizedHost = NormalizeSiteHost(uri.ToString()) ?? uri.Host.ToLowerInvariant();
        return $"{normalizedHost}|{normalizedQuery}";
    }

    private static string? GetOpenUrlForThrottle(ActionIntent intent)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action != "open_url")
        {
            return null;
        }

        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        var url = GetParameter(parameters, "url") ?? intent.Target;
        return string.IsNullOrWhiteSpace(url) ? null : url.Trim();
    }

    internal static string? NormalizeSiteHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        return host.Length > 0 ? host : null;
    }

    internal static bool IsSearchEngineUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;
        var query = uri.Query;

        if ((host.Equals("google.com", StringComparison.Ordinal) ||
             host.StartsWith("google.", StringComparison.Ordinal) ||
             host.Contains(".google.", StringComparison.Ordinal) ||
             host.EndsWith(".google.com", StringComparison.Ordinal)) &&
            path.StartsWith("/search", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((host.Equals("bing.com", StringComparison.Ordinal) ||
             host.EndsWith(".bing.com", StringComparison.Ordinal)) &&
            path.StartsWith("/search", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((host.Equals("duckduckgo.com", StringComparison.Ordinal) ||
             host.EndsWith(".duckduckgo.com", StringComparison.Ordinal)) &&
            query.Contains("q=", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (host.Equals("search.yahoo.com", StringComparison.Ordinal) &&
            path.StartsWith("/search", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (host.Equals("search.brave.com", StringComparison.Ordinal) &&
            path.StartsWith("/search", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsBrowserInternalPageIntent(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action is not ("click_element" or "open_url"))
        {
            return false;
        }

        if (ContainsBrowserInternalPage(intent.Target) ||
            ContainsBrowserInternalPage(ResolveTargetName(intent, grounding)))
        {
            return true;
        }

        if (intent.Parameters is not null)
        {
            foreach (var value in intent.Parameters.Values)
            {
                if (ContainsBrowserInternalPage(value))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ContainsBrowserInternalPage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("edge://", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("chrome://", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("about:config", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool GoalAllowsBrowserInternalPage(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal))
        {
            return false;
        }

        return goal.Contains("edge://", StringComparison.OrdinalIgnoreCase) ||
               goal.Contains("chrome://", StringComparison.OrdinalIgnoreCase) ||
               Regex.IsMatch(
                   goal,
                   @"\b(?:flags|settings)\b",
                   RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal static bool IsUnrequestedAiChatTarget(string? goal, string? resolvedTargetName)
    {
        if (string.IsNullOrWhiteSpace(resolvedTargetName))
        {
            return false;
        }

        var target = resolvedTargetName.Trim();
        var isAiTarget =
            Regex.IsMatch(
                target,
                @"^(message|ask|chat with)\s+(deepseek|chatgpt|copilot|claude|gemini|perplexity)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            GenericAiChatTargetRegex.IsMatch(target) ||
            Regex.IsMatch(
                target,
                @"duck\.ai",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!isAiTarget)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(goal))
        {
            return true;
        }

        if (ExplicitAiChatPermissionRegex.IsMatch(goal))
        {
            return false;
        }

        var normalizedGoal = goal.ToLowerInvariant();
        return !normalizedGoal.Contains("deepseek", StringComparison.Ordinal) &&
               !normalizedGoal.Contains("chatgpt", StringComparison.Ordinal) &&
               !normalizedGoal.Contains("copilot", StringComparison.Ordinal) &&
               !normalizedGoal.Contains("claude", StringComparison.Ordinal) &&
               !normalizedGoal.Contains("gemini", StringComparison.Ordinal) &&
               !normalizedGoal.Contains("perplexity", StringComparison.Ordinal) &&
               !normalizedGoal.Contains("duck.ai", StringComparison.Ordinal) &&
               !normalizedGoal.Contains("ai chat", StringComparison.Ordinal);
    }

    private static bool IsLiveClickToolAction(LiveToolAction action)
    {
        if (action.Kind == LiveToolActionKind.ClickTag)
        {
            return true;
        }

        if (action.Kind != LiveToolActionKind.ExecuteIntent)
        {
            return false;
        }

        var actionType = action.Intent?.ActionType?.Trim().ToLowerInvariant();
        return actionType is "click_element" or "click_coords" or "vision_click";
    }

    private static bool TryGetLiveClickSignature(
        ActionIntent intent,
        CapturedFrame? frame,
        IReadOnlyList<UIElement>? groundings,
        out string targetId,
        out bool hasPixelPoint,
        out double pixelX,
        out double pixelY)
    {
        targetId = string.Empty;
        hasPixelPoint = false;
        pixelX = 0d;
        pixelY = 0d;

        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action == "click_element")
        {
            targetId = (intent.Target ?? string.Empty).Trim();
            var element = FindGroundedElementById(groundings, targetId);
            var box = element?.BoundingBox;
            if (box is not null && frame is { Width: > 0, Height: > 0 } &&
                double.IsFinite(box.X) && double.IsFinite(box.Y) &&
                double.IsFinite(box.Width) && double.IsFinite(box.Height) &&
                box.Width > 0 && box.Height > 0)
            {
                pixelX = box.X - frame.X + (box.Width / 2d);
                pixelY = box.Y - frame.Y + (box.Height / 2d);
                hasPixelPoint = double.IsFinite(pixelX) && double.IsFinite(pixelY);
            }

            return targetId.Length > 0 || hasPixelPoint;
        }

        if (action is not ("click_element" or "click_coords" or "vision_click"))
        {
            return false;
        }

        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        if (!double.TryParse(
                GetParameter(parameters, "x"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var normalizedX) ||
            !double.TryParse(
                GetParameter(parameters, "y"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var normalizedY) ||
            !double.IsFinite(normalizedX) ||
            !double.IsFinite(normalizedY))
        {
            return false;
        }

        var width = frame is { Width: > 0 } ? frame.Width : 1000d;
        var height = frame is { Height: > 0 } ? frame.Height : 1000d;
        hasPixelPoint = true;
        pixelX = normalizedX * width;
        pixelY = normalizedY * height;
        return double.IsFinite(pixelX) && double.IsFinite(pixelY);
    }

    private static double ClickDistancePixels(
        double x1,
        double y1,
        double x2,
        double y2)
    {
        var dx = x1 - x2;
        var dy = y1 - y2;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static bool HasGroundingElementId(
        IReadOnlyList<UIElement>? groundings,
        string? id)
    {
        if (groundings is null || string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var target = id.Trim();
        foreach (var element in groundings)
        {
            if (element is not null &&
                string.Equals(
                    (element.Id ?? string.Empty).Trim(),
                    target,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static GroundedElement? FindGroundedElementById(
        IReadOnlyList<UIElement>? groundings,
        string? id)
    {
        if (groundings is null || string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var target = id.Trim();
        foreach (var element in groundings)
        {
            if (element is GroundedElement grounded &&
                string.Equals(
                    (grounded.Id ?? string.Empty).Trim(),
                    target,
                    StringComparison.OrdinalIgnoreCase))
            {
                return grounded;
            }
        }

        return null;
    }

    private static HashSet<string> CollectElementIdentityKeys(
        IReadOnlyList<UIElement>? elements)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (elements is null)
        {
            return keys;
        }

        foreach (var element in elements)
        {
            if (element is null)
            {
                continue;
            }

            var key = UiElementIdentity.Key(element);
            if (!string.IsNullOrEmpty(key))
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    private static int? FindTagForMatch(
        IReadOnlyList<TaggedElement>? tags,
        UiElementMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);
        var matchElement = match.Element;
        if (tags is null || tags.Count == 0 || matchElement is null)
        {
            return null;
        }

        var id = match.Id?.Trim();
        if (!string.IsNullOrEmpty(id))
        {
            foreach (var tagged in tags)
            {
                if (tagged?.Element is not null &&
                    string.Equals(
                        (tagged.Element.Id ?? string.Empty).Trim(),
                        id,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return tagged.Tag;
                }
            }
        }

        if (matchElement is not null)
        {
            foreach (var tagged in tags)
            {
                if (ReferenceEquals(tagged?.Element, matchElement))
                {
                    return tagged.Tag;
                }
            }
        }

        foreach (var tagged in tags)
        {
            var element = tagged?.Element;
            if (element is null)
            {
                continue;
            }

            if (!string.Equals(
                    (element.Name ?? string.Empty).Trim(),
                    (match.Name ?? string.Empty).Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(
                    UiElementIdentity.Key(element),
                    UiElementIdentity.Key(matchElement!),
                    StringComparison.Ordinal))
            {
                return tagged!.Tag;
            }
        }

        return null;
    }

    private static bool IsSelectedTabItem(UIElement? element)
    {
        if (element is null)
        {
            return false;
        }

        var controlType = element.ControlType ?? string.Empty;
        if (!controlType.Contains("TabItem", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stateSummary = element is GroundedElement grounded
            ? grounded.StateSummary ?? string.Empty
            : string.Empty;
        return stateSummary.Contains("Selected", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBrowserTabSwitchCandidate(
        ActionIntent intent,
        CapturedFrame frame,
        IReadOnlyList<UIElement>? groundings)
    {
        if (!ActionExecutor.IsBrowserProcess(frame.ProcessName))
        {
            return false;
        }

        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action == "click_coords")
        {
            var parameters = intent.Parameters ?? new Dictionary<string, string>();
            return double.TryParse(
                       GetParameter(parameters, "y"),
                       NumberStyles.Float,
                       CultureInfo.InvariantCulture,
                       out var normalizedY) &&
                   double.IsFinite(normalizedY) &&
                   normalizedY <= BrowserTabBarMaxNormalizedY;
        }

        if (action != "click_element")
        {
            return false;
        }

        var target = intent.Target?.Trim();
        if (string.IsNullOrEmpty(target) || groundings is null)
        {
            return false;
        }

        foreach (var element in groundings)
        {
            if (element is null || string.IsNullOrWhiteSpace(element.ControlType))
            {
                continue;
            }

            if (!string.Equals(element.Id, target, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(element.Name, target, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (element.ControlType.Contains("TabItem", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsViewTargetIntent(ActionIntent intent)
    {
        var target = intent.Target?.Trim();
        return !string.IsNullOrEmpty(target) &&
               target.StartsWith("view_", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildRestHistorySignature(ActionIntent intent)
    {
        var baseSignature = $"{intent.ActionType} {intent.Target}";
        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action is null)
        {
            return baseSignature;
        }

        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        if (action == "key_combo")
        {
            var rawKeys = GetParameter(parameters, "keys");
            if (string.IsNullOrWhiteSpace(rawKeys))
            {
                return baseSignature;
            }

            var keys = rawKeys
                .Replace(" ", string.Empty, StringComparison.Ordinal)
                .ToLowerInvariant();
            return $"{baseSignature} {keys}";
        }

        if (action is not ("scroll" or "click_coords" or "vision_click"))
        {
            return baseSignature;
        }

        var details = new List<string>();
        if (action == "scroll")
        {
            var direction = GetParameter(parameters, "direction")?.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(direction))
            {
                details.Add(direction);
            }
        }

        var coordinates = FormatRestCoordinates(parameters);
        if (coordinates is not null)
        {
            details.Add(coordinates);
        }

        return details.Count == 0
            ? baseSignature
            : $"{baseSignature} {string.Join(' ', details)}";
    }

    private static string? FormatRestCoordinates(IDictionary<string, string> parameters)
    {
        if (!double.TryParse(
                GetParameter(parameters, "x"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var x) ||
            !double.TryParse(
                GetParameter(parameters, "y"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var y))
        {
            return null;
        }

        var roundedX = Math.Round(x, 3).ToString("F3", CultureInfo.InvariantCulture);
        var roundedY = Math.Round(y, 3).ToString("F3", CultureInfo.InvariantCulture);
        return $"{roundedX},{roundedY}";
    }

    private static bool IsConsecutiveOnlyRestRepeat(ActionIntent intent)
    {
        var action = intent.ActionType?.Trim();
        return string.Equals(action, "key_combo", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(action, "scroll", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetParameter(IDictionary<string, string> parameters, string key)
    {
        foreach (var pair in parameters)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private async Task<ExecutionReceipt?> ProcessIntentAsync(
        ActionIntent intent,
        CapturedFrame before,
        IntPtr targetHwnd,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct,
        string? goal = null,
        Action<string, double>? onStageTiming = null,
        TaskContext? taskContext = null)
    {
        _runLog?.Log(
            "intent",
            $"action={intent.ActionType} target={intent.Target} " +
            $"targetName=\"{DescribeTarget(intent, grounding)}\" " +
            $"grounding={grounding?.Count ?? 0}");
        PolicyResult policy;
        try
        {
            // Hard gate: every intent goes through SafetyPolicy before execution.
            // The resolved element name and the visible element names are passed
            // too: an opaque target like "uia-12" can be the Leave button, and a
            // visible leave/confirmation dialog makes any click sensitive.
            policy = EvaluateSafetyPolicy(intent, grounding);

            // Blind coordinate clicks in the top-right caption zone hit the
            // window Close (×) button even when no UIA label exists.
            if (policy is { Decision: PolicyDecision.Allowed } &&
                IsTopRightCloseClick(intent, before))
            {
                policy = new PolicyResult
                {
                    Decision = PolicyDecision.NeedsConfirmation,
                    Reason = "This click targets the window Close (×) button. Confirm before proceeding."
                };
            }

            // Never redirect an ordinary task into an AI chat box the user did
            // not ask us to use. Clicking/typing on one requires confirmation.
            if (policy is { Decision: PolicyDecision.Allowed } &&
                intent.ActionType?.Trim().ToLowerInvariant() is "click_element" or "type_text" &&
                IsUnrequestedAiChatTarget(goal, ResolveTargetName(intent, grounding) ?? intent.Target))
            {
                policy = new PolicyResult
                {
                    Decision = PolicyDecision.NeedsConfirmation,
                    Reason = "This targets an AI chat box you didn't ask to use. Confirm before proceeding."
                };
            }

            // Browser internal pages (edge://, chrome://, about:config) can
            // change browser flags/settings; confirm unless the user's goal
            // explicitly asked for them.
            if (policy is { Decision: PolicyDecision.Allowed } &&
                IsBrowserInternalPageIntent(intent, grounding) &&
                !GoalAllowsBrowserInternalPage(goal))
            {
                policy = new PolicyResult
                {
                    Decision = PolicyDecision.NeedsConfirmation,
                    Reason = "This targets a browser internal page (edge://, chrome://, or about:config). Confirm before proceeding."
                };
            }
            _runLog?.Log(
                "safety",
                $"action={intent.ActionType} target={intent.Target} " +
                $"decision={policy?.Decision.ToString() ?? "null"} " +
                $"reason=\"{policy?.Reason ?? string.Empty}\"");
        }
        catch (Exception ex)
        {
            _runLog?.LogException("safety", ex, $"action={intent.ActionType} target={intent.Target}");
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                $"Safety evaluation failed: {ex.Message}",
                false);
        }

        if (policy is null)
        {
            _runLog?.Log("safety", $"action={intent.ActionType} decision=null");
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                "Safety policy returned no decision.",
                false);
        }

        if (policy.Decision == PolicyDecision.Blocked)
        {
            _runLog?.Log("safety", $"action={intent.ActionType} decision=Blocked");
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                string.IsNullOrWhiteSpace(policy.Reason) ? "Blocked by safety policy." : policy.Reason,
                false)
            {
                Blocked = true
            };
        }

        if (policy.Decision == PolicyDecision.NeedsConfirmation)
        {
            var description = string.IsNullOrWhiteSpace(policy.Reason)
                ? $"Confirm action '{intent.ActionType}' on '{intent.Target}'?"
                : policy.Reason;

            _runLog?.Log("confirmation", $"requested action={intent.ActionType} target={intent.Target}");

            bool? approved;
            try
            {
                approved = await RequestConfirmationAsync(description, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _runLog?.Log("confirmation", "cancelled");
                return CancelledReceipt(intent);
            }

            if (approved is null)
            {
                _runLog?.Log("confirmation", "cancelled");
                return CancelledReceipt(intent);
            }

            _runLog?.Log("confirmation", $"decision={(approved.Value ? "approved" : "denied")}");

            if (!approved.Value)
            {
                return new ExecutionReceipt(
                    intent,
                    ActionStatus.Failed,
                    null,
                    "Cancelled by user.",
                    false);
            }
        }

        var actionType = intent.ActionType?.Trim().ToLowerInvariant();
        var appQuery = GetParameter(intent.Parameters ?? new Dictionary<string, string>(), "app") ?? intent.Target;
        if (actionType == "focus_window" || actionType == "launch_app")
        {
            if (!new SafeCatalog().TryResolve(intent, out _))
            {
                return new ExecutionReceipt(
                    intent,
                    ActionStatus.Failed,
                    null,
                    $"Blocked: unknown or unsafe intent '{intent.ActionType}'.",
                    false)
                {
                    Blocked = true
                };
            }

            var alreadyOpen = FindOpenWindow(appQuery);
            if (actionType == "focus_window" && alreadyOpen is null)
            {
                return new ExecutionReceipt(
                    intent,
                    ActionStatus.Failed,
                    null,
                    "Window not found; use launch_app if needed.",
                    false);
            }

            if (alreadyOpen is not null)
            {
                var focused = false;
                try
                {
                    focused = _windowProvider is IForegroundWindowSource foreground &&
                              foreground.GetForegroundHwnd() == alreadyOpen.Hwnd;
                    if (!focused && _windowProvider is IWindowFocuser windowFocuser)
                    {
                        focused = windowFocuser.EnsureForeground(alreadyOpen.Hwnd);
                    }
                }
                catch (Exception ex)
                {
                    _runLog?.LogException("focus", ex, $"query=\"{appQuery}\"");
                }

                if (focused)
                {
                    if (taskContext is not null)
                    {
                        taskContext.PinnedHwnd = alreadyOpen.Hwnd;
                        taskContext.PinnedProcessName = alreadyOpen.ProcessName;
                    }

                    _runLog?.Log(
                        "window",
                        $"focus-existing action={actionType} query=\"{appQuery}\" " +
                        $"hwnd=0x{alreadyOpen.Hwnd.ToInt64():X} process={alreadyOpen.ProcessName}");
                    return new ExecutionReceipt(
                        intent,
                        ActionStatus.Success,
                        "VettedLaunch",
                        null,
                        Verified: true);
                }

                if (actionType == "focus_window")
                {
                    return new ExecutionReceipt(
                        intent,
                        ActionStatus.Failed,
                        null,
                        "The matching window could not be focused.",
                        false);
                }
            }
        }

        // Snapshot existing windows before a launch-style action so the settle
        // phase can detect the new (or re-focused) window it opens instead of
        // sleeping a fixed amount of time.
        HashSet<IntPtr>? launchSnapshot = null;
        if (AlwaysRetargetsAfterAction(intent))
        {
            launchSnapshot = SnapshotWindowHandles();
        }

        // A Win-key shell hotkey (Win, Win+X, Win+S, Win+A, Win+I) opens a
        // shell surface. The immediately following action must not force the
        // old target window back to the foreground or the shell menu closes.
        var skipFocusForShellMenu = _lastWasShellHotkey;
        _lastWasShellHotkey = IsShellHotkey(intent);

        ActionReceipt actionReceipt;
        var executeWatch = Stopwatch.StartNew();
        try
        {
            var working = StatusNarrator.For(StatusPhase.Execute);
            _hudAdapter.SetRunning(working);
            RaiseStatus(working);
            await FocusTargetForInputAsync(intent, targetHwnd, ct, skipFocusForShellMenu)
                .ConfigureAwait(false);
            _runLog?.Log("execute", $"start action={intent.ActionType} target={intent.Target}");
            actionReceipt = await ExecuteAsync(intent, grounding, before, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _runLog?.Log("execute", "cancelled");
            return CancelledReceipt(intent);
        }
        catch (Exception ex)
        {
            _runLog?.LogException("execute", ex, $"action={intent.ActionType} target={intent.Target}");
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                $"Execution error: {ex.Message}",
                false);
        }
        finally
        {
            executeWatch.Stop();
            onStageTiming?.Invoke("execute", executeWatch.Elapsed.TotalMilliseconds);
        }

        if (actionReceipt is null)
        {
            _runLog?.Log("execute", "executor returned no receipt");
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                "Executor returned no receipt.",
                false);
        }

        var mechanism = ExtractMechanism(actionReceipt.Message);
        _runLog?.Log(
            "mechanism",
            $"action={intent.ActionType} target={intent.Target} mechanism={mechanism?.ToString() ?? "none"}");
        _runLog?.Log(
            "invoke",
            $"action={intent.ActionType} status={actionReceipt.Status} " +
            $"success={(actionReceipt.Status == ActionStatus.Success)} " +
            $"detail=\"{Truncate(actionReceipt.Message, 300)}\"");
        _runLog?.Log(
            "execute",
            $"action={intent.ActionType} status={actionReceipt.Status} " +
            $"mechanism={mechanism ?? "-"} message=\"{Truncate(actionReceipt.Message, 300)}\"");
        if (actionReceipt.Status != ActionStatus.Success)
        {
            return new ExecutionReceipt(
                intent,
                actionReceipt.Status,
                mechanism,
                string.IsNullOrWhiteSpace(actionReceipt.Message)
                    ? "Execution failed."
                    : actionReceipt.Message,
                false);
        }

        if (IsSystemPower(intent))
        {
            // A confirmed OS power action is a terminal success: there is no
            // useful settle/recapture/verification pass once the executor
            // reports the vetted call succeeded (lock/sleep/restart/shutdown).
            _runLog?.Log(
                "power",
                $"action={intent.Target} status=success terminal=true");
            return new ExecutionReceipt(
                intent,
                ActionStatus.Success,
                mechanism,
                null,
                Verified: true);
        }

        if (IsCloseWindowIntent(intent, ResolveTargetName(intent, grounding), policy))
        {
            if (_minPostActionSettle > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _runLog?.Log("window", "close-settle cancelled");
                    return CancelledReceipt(intent);
                }
            }

            if (CaptureTargetWindow(targetHwnd).Frame is null)
            {
                _runLog?.Log(
                    "window",
                    $"closed action={intent.ActionType} target={intent.Target} " +
                    $"hwnd=0x{targetHwnd.ToInt64():X}");
                return new ExecutionReceipt(
                    intent,
                    ActionStatus.Success,
                    mechanism,
                    TargetWindowClosedMessage,
                    Verified: true);
            }
        }

        ScreenObservation? observation = null;
        string? settleFailure = null;
        IntPtr launchedHwnd = IntPtr.Zero;
        var settleWatch = Stopwatch.StartNew();
        try
        {
            var checking = StatusNarrator.For(StatusPhase.Settle);
            _hudAdapter.SetRunning(checking);
            RaiseStatus(checking);
            observation = await _settleWatcher.WatchAsync().ConfigureAwait(false);
            _runLog?.Log(
                "settle",
                $"status={observation?.Status.ToString() ?? "null"} " +
                $"elapsedMs={observation?.ElapsedMs ?? 0} note=\"{observation?.Note ?? string.Empty}\"");
            (settleFailure, launchedHwnd) = await WaitForPostActionSettleAsync(
                    intent,
                    observation,
                    before,
                    targetHwnd,
                    launchSnapshot,
                    ct)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _runLog?.Log("settle", "cancelled");
            return CancelledReceipt(intent);
        }
        catch (Exception ex)
        {
            _runLog?.LogException("settle", ex, $"action={intent.ActionType}");
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                mechanism,
                $"Settle watcher failed: {ex.Message}",
                false);
        }
        finally
        {
            settleWatch.Stop();
            onStageTiming?.Invoke("settle", settleWatch.Elapsed.TotalMilliseconds);
        }

        var settled = observation?.Status is ScreenStatus.Settled or ScreenStatus.NoChange;

        ct.ThrowIfCancellationRequested();

        var verifying = StatusNarrator.For(StatusPhase.Verify);
        _hudAdapter.SetRunning(verifying, 1);
        RaiseStatus(verifying);

        CapturedFrame? after = null;
        VerificationResult verification;
        var verifyWatch = Stopwatch.StartNew();
        try
        {
            if (MaySwitchTargetWindow(intent))
            {
                // A launch or Enter can move the active window. Prefer the new
                // foreground window for the verification frame when it changed.
                // When a launch window was detected, retarget directly onto it
                // instead of re-probing the foreground (which may still be the
                // old browser window while the new app is still painting).
                var retargetHwnd = AlwaysRetargetsAfterAction(intent) && launchedHwnd != IntPtr.Zero
                    ? launchedHwnd
                    : IntPtr.Zero;
                var (retargeted, newHwnd) = CaptureTargetWindow(retargetHwnd);
                if (newHwnd != IntPtr.Zero &&
                    IsUsableTargetFrame(retargeted) &&
                    (AlwaysRetargetsAfterAction(intent) || newHwnd != targetHwnd))
                {
                    // Ensure the newly launched/restored app (e.g. minimized
                    // Word) is in the foreground before verification captures it.
                    if (newHwnd != targetHwnd && _windowProvider is IWindowFocuser focuser)
                    {
                        try
                        {
                            focuser.EnsureForeground(newHwnd);
                        }
                        catch
                        {
                            // Focus failure must not block verification.
                        }
                    }

                    _runLog?.Log(
                        "window",
                        $"retarget action={intent.ActionType} " +
                        $"from=0x{targetHwnd.ToInt64():X} to=0x{newHwnd.ToInt64():X}");
                    targetHwnd = newHwnd;
                    after = retargeted;
                }
            }

            if (after is null)
            {
                var (fallbackAfter, fallbackHwnd) = CaptureTargetWindow(targetHwnd);
                after = fallbackAfter;
                if (fallbackHwnd != IntPtr.Zero)
                {
                    targetHwnd = fallbackHwnd;
                }
            }

            // Local commands may not have a capturable target window; still run the
            // verification step against the same baseline instead of skipping it.
            if (before.PngBytes is null or { Length: 0 })
            {
                after = before;
            }

            if (after is null)
            {
                verification = new VerificationResult(
                    false,
                    "Unable to re-capture target window for verification.");
            }
            else
            {
                try
                {
                    verification = await _verification
                        .VerifyAsync(
                            before,
                            after,
                            EnrichVerificationIntent(intent, actionReceipt.Message))
                        .ConfigureAwait(false)
                        ?? new VerificationResult(false, "Verification returned no result.");
                    ct.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _runLog?.Log("verify", "cancelled");
                    return CancelledReceipt(intent);
                }
                catch (Exception ex)
                {
                    _runLog?.LogException("verify", ex, $"action={intent.ActionType}");
                    verification = new VerificationResult(false, $"Verification error: {ex.Message}");
                }
            }
        }
        finally
        {
            verifyWatch.Stop();
            onStageTiming?.Invoke("verify", verifyWatch.Elapsed.TotalMilliseconds);
        }

        _runLog?.Log(
            "verify",
            $"action={intent.ActionType} success={verification.Success} " +
            $"reason=\"{verification.Reason ?? string.Empty}\"");

        var verified = verification.Success && settleFailure is null;
        string? error = null;
        if (settleFailure is not null)
        {
            error = settleFailure;
        }
        else if (!verification.Success)
        {
            error = string.IsNullOrWhiteSpace(verification.Reason)
                ? "Verification failed."
                : verification.Reason;
        }
        else if (!settled)
        {
            // Verification already succeeded; a Loading observation with zero
            // elapsed ms is just the no-op frame source's initial sample.
            var loadingNoop =
                observation?.Status == ScreenStatus.Loading &&
                observation.ElapsedMs == 0;
            if (!loadingNoop)
            {
                error = $"Screen did not settle ({observation?.Status}).";
            }
        }

        return new ExecutionReceipt(
            intent,
            ActionStatus.Success,
            mechanism,
            error,
            verified);
    }

    private async Task<(string? SettleFailure, IntPtr LaunchedHwnd)> WaitForPostActionSettleAsync(
        ActionIntent intent,
        ScreenObservation? observation,
        CapturedFrame before,
        IntPtr targetHwnd,
        HashSet<IntPtr>? launchSnapshot,
        CancellationToken ct)
    {
        if (_minPostActionSettle <= TimeSpan.Zero)
        {
            return (null, IntPtr.Zero);
        }

        if (AlwaysRetargetsAfterAction(intent))
        {
            var (appeared, launchedHwnd) = await WaitForLaunchedWindowAsync(
                    intent,
                    launchSnapshot ?? new HashSet<IntPtr>(),
                    before,
                    targetHwnd,
                    ct)
                .ConfigureAwait(false);
            return (appeared ? null : LaunchWindowTimeoutMessage, launchedHwnd);
        }

        if ((observation?.ElapsedMs ?? 0) >= 150)
        {
            return (null, IntPtr.Zero);
        }

        // Production's settle watcher has no frame source and returns
        // immediately; give the target app time to repaint before the
        // re-capture and verification step. Non-launch actions such as Win+R
        // poll for the new foreground window in ~100ms slices instead of always
        // sleeping the full cap.
        var capMs = Math.Min(_minPostActionSettle.TotalMilliseconds, 350);
        if (capMs <= 0)
        {
            return (null, IntPtr.Zero);
        }

        const double pollMs = 100;

        var waitsForNewWindow = MaySwitchTargetWindow(intent);
        var waitedMs = 0d;
        while (waitedMs < capMs)
        {
            ct.ThrowIfCancellationRequested();
            var slice = Math.Min(pollMs, capMs - waitedMs);
            await Task.Delay(TimeSpan.FromMilliseconds(slice), ct).ConfigureAwait(false);
            waitedMs += slice;
            if (waitsForNewWindow && HasNewForegroundWindow(targetHwnd))
            {
                break;
            }
        }

        _runLog?.Log(
            "settle",
            $"post-action wait={waitedMs:0}ms cap={capMs:0}ms action={intent.ActionType}");
        return (null, IntPtr.Zero);
    }

    /// <summary>
    /// Polls for the window opened by a launch-style action until it produces
    /// a valid painted frame (at least 2048 bytes), then waits once for the
    /// initial UI to finish painting. For open_url/web_search in an already
    /// open browser, a significant change of the foreground target frame is
    /// <returns>(Appeared, LaunchedHwnd) — LaunchedHwnd is IntPtr.Zero when not found.</returns>
    /// treated as a newly opened tab. Returns false on timeout.
    /// </summary>
    private async Task<(bool Appeared, IntPtr LaunchedHwnd)> WaitForLaunchedWindowAsync(
        ActionIntent intent,
        HashSet<IntPtr> snapshot,
        CapturedFrame before,
        IntPtr targetHwnd,
        CancellationToken ct)
    {
        var expectedProcess = GetLaunchedProcessName(intent);
        var pollInterval = _launchPollInterval;
        var timeout = _launchWindowTimeout;
        var elapsed = TimeSpan.Zero;
        var canDetectSameWindowTab =
            string.Equals(intent.ActionType?.Trim(), "open_url", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(intent.ActionType?.Trim(), "open_file", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(intent.ActionType?.Trim(), "web_search", StringComparison.OrdinalIgnoreCase);
        var tabPaintSettleDelay = _minPostActionSettle > TimeSpan.Zero
            ? (_launchPaintSettleDelay == DefaultLaunchPaintSettleDelay
                ? DefaultTabPaintSettleDelay
                : _launchPaintSettleDelay)
            : TimeSpan.Zero;

        while (elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var slice = elapsed + pollInterval > timeout
                ? timeout - elapsed
                : pollInterval;
            await Task.Delay(slice, ct).ConfigureAwait(false);
            elapsed += slice;

            if (TryFindPaintedLaunchedWindow(snapshot, expectedProcess, out var window) && window is not null)
            {
                // Restore minimized windows (e.g. Word) and bring the newly
                // launched app to the foreground before the paint settle delay.
                if (_windowProvider is IWindowFocuser focuser)
                {
                    try
                    {
                        focuser.EnsureForeground(window.Hwnd);
                    }
                    catch
                    {
                        // Focus failure must not block launch detection.
                    }
                }

                _runLog?.Log(
                    "settle",
                    $"launch-window detected hwnd=0x{window.Hwnd.ToInt64():X} " +
                    $"waited={elapsed.TotalMilliseconds:0}ms action={intent.ActionType}");
                return (true, window.Hwnd);
            }

            if (canDetectSameWindowTab &&
                before.PngBytes is { Length: > 0 } &&
                TargetWindowIsForeground(targetHwnd) &&
                HasForegroundTargetFrameChanged(targetHwnd, before))
            {
                if (tabPaintSettleDelay > TimeSpan.Zero)
                {
                    await Task.Delay(tabPaintSettleDelay, ct).ConfigureAwait(false);
                }

                _runLog?.Log(
                    "settle",
                    $"launch-window tab-change detected hwnd=0x{targetHwnd.ToInt64():X} " +
                    $"waited={elapsed.TotalMilliseconds:0}ms action={intent.ActionType}");
                return (true, targetHwnd);
            }
        }

        _runLog?.Log(
            "settle",
            $"launch-window timeout waited={timeout.TotalMilliseconds:0}ms " +
            $"action={intent.ActionType}");
        return (false, IntPtr.Zero);
    }

    private bool TargetWindowIsForeground(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero)
        {
            return false;
        }

        if (_windowProvider is IForegroundWindowSource foregroundSource)
        {
            try
            {
                return foregroundSource.GetForegroundHwnd() == targetHwnd;
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    private bool HasForegroundTargetFrameChanged(IntPtr targetHwnd, CapturedFrame before)
    {
        CapturedFrame? after;
        try
        {
            after = _windowProvider.CaptureTarget(window =>
                window.Hwnd == targetHwnd && !_exclusion.IsExcluded(window));
        }
        catch
        {
            return false;
        }

        if (after?.PngBytes is not { } afterBytes ||
            afterBytes.Length < MinUsableTargetCaptureBytes ||
            before.PngBytes is not { } beforeBytes ||
            beforeBytes.Length == 0)
        {
            return false;
        }

        if (before.Width != after.Width || before.Height != after.Height)
        {
            return true;
        }

        // A new tab usually changes the compressed screenshot size; when the
        // size is within 3% also compare the bytes so same-sized new content is
        // still detected quickly.
        var lengthDelta = Math.Abs(afterBytes.Length - beforeBytes.Length);
        if (lengthDelta > beforeBytes.Length * 0.03)
        {
            return true;
        }

        return !beforeBytes.AsSpan().SequenceEqual(afterBytes);
    }

    private bool TryFindPaintedLaunchedWindow(
        HashSet<IntPtr> snapshot,
        string? expectedProcess,
        out CapturedWindow? matched)
    {
        matched = null;
        IReadOnlyList<CapturedWindow> windows;
        try
        {
            windows = _windowProvider.Enumerate() ?? Array.Empty<CapturedWindow>();
        }
        catch
        {
            return false;
        }

        foreach (var window in windows)
        {
            if (window is null ||
                _exclusion.IsExcluded(window) ||
                window.Width < MinUsableTargetWidth ||
                window.Height < MinUsableTargetHeight)
            {
                continue;
            }

            var isNew = !snapshot.Contains(window.Hwnd);
            var matchesProcess = expectedProcess is not null &&
                                 ProcessNamesMatch(window.ProcessName, expectedProcess);
            if (!isNew && !matchesProcess)
            {
                continue;
            }

            CapturedFrame? frame;
            try
            {
                frame = _windowProvider.CaptureTarget(candidate =>
                    candidate.Hwnd == window.Hwnd && !_exclusion.IsExcluded(candidate));
            }
            catch
            {
                frame = null;
            }

            if (frame is not null &&
                frame.PngBytes is { Length: >= MinLaunchedWindowPaintBytes })
            {
                matched = window;
                return true;
            }
        }

        return false;
    }

    private HashSet<IntPtr> SnapshotWindowHandles()
    {
        var handles = new HashSet<IntPtr>();
        try
        {
            var windows = _windowProvider.Enumerate();
            if (windows is not null)
            {
                foreach (var window in windows)
                {
                    if (window is not null)
                    {
                        handles.Add(window.Hwnd);
                    }
                }
            }
        }
        catch
        {
            // Treat an unreadable window list as empty so detection still
            // works; a failure here must never break action execution.
        }

        return handles;
    }

    private static string? GetLaunchedProcessName(ActionIntent intent)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action != "launch_app")
        {
            return null;
        }

        var app = GetParameter(
            intent.Parameters ?? new Dictionary<string, string>(),
            "app") ?? intent.Target;
        if (string.IsNullOrWhiteSpace(app))
        {
            return null;
        }

        var trimmed = app.Trim();
        var lastSlash = trimmed.LastIndexOfAny(['\\', '/']);
        if (lastSlash >= 0)
        {
            trimmed = trimmed[(lastSlash + 1)..];
        }

        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed.Length > 0 ? trimmed : null;
    }

    private static bool ProcessNamesMatch(string? windowProcess, string expected)
    {
        if (string.IsNullOrWhiteSpace(windowProcess))
        {
            return false;
        }

        var actual = windowProcess.Trim();
        if (actual.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            actual = actual[..^4];
        }

        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private bool HasNewForegroundWindow(IntPtr previousHwnd)
    {
        try
        {
            if (_windowProvider is IForegroundWindowSource foreground)
            {
                var current = foreground.GetForegroundHwnd();
                return current != IntPtr.Zero && current != previousHwnd;
            }

            var windows = _windowProvider.Enumerate();
            return windows is not null &&
                   windows.Any(window =>
                       window is not null &&
                       window.Hwnd != previousHwnd &&
                       !_exclusion.IsExcluded(window));
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool?> RequestConfirmationAsync(string description, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            _pendingConfirmation = completion;
        }

        _hudAdapter.ShowConfirmation(description);
        RaiseStatus(StatusNarrator.For(StatusPhase.Confirmation));

        try
        {
            return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pendingConfirmation, completion))
                {
                    _pendingConfirmation = null;
                }
            }
        }
    }

    private async Task<PlanOutcome?> ConsultPlannerAsync(
        string command,
        IReadOnlyList<UIElement>? grounding,
        CapturedFrame before,
        IReadOnlyList<string>? history,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var consultCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        consultCts.CancelAfter(ConsultPlannerTimeout);

        try
        {
            var outcome = await PlanAsync(command, grounding, before, history, consultCts.Token)
                .WaitAsync(consultCts.Token)
                .ConfigureAwait(false);
            _runLog?.Log(
                "plan",
                $"consult attempt=1 intents={outcome.Intents.Count}" +
                (outcome.AnswerText is { Length: > 0 } answer
                    ? $" answerChars={answer.Length}"
                    : string.Empty));
            return outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _runLog?.Log(
                "plan",
                $"consult timeout after {ConsultPlannerTimeout.TotalSeconds:0}s");
            return null;
        }
        catch (Exception ex)
        {
            _runLog?.LogException("plan", ex, "consult attempt=1");
            return null;
        }
    }

    private async Task<PlanOutcome?> PlanWithBoundedRetryAsync(
        string command,
        IReadOnlyList<UIElement>? grounding,
        CapturedFrame before,
        IReadOnlyList<string>? history,
        int restFailures,
        CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxPlannerAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (attempt > 1)
            {
                // Exponential backoff between retries: 1s, then 2s.
                var delay = TimeSpan.FromSeconds(attempt - 1);
                _runLog?.Log(
                    "plan",
                    $"backoff {delay.TotalSeconds:0}s before attempt={attempt}");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }

            // Bound each attempt individually so retries can never stack long
            // transport timeouts.
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(PerAttemptTimeout);

            try
            {
                var outcome = await PlanAsync(
                        command,
                        grounding,
                        before,
                        history,
                        attemptCts.Token,
                        enableThinking: restFailures > 0 || attempt > 1)
                    .ConfigureAwait(false);

                if (outcome.AnswerText is { } answer)
                {
                    _runLog?.Log("plan", $"attempt={attempt} answer chars={answer.Length}");
                    return outcome;
                }

                if (outcome.Intents.Count == 0)
                {
                    // Valid reply with zero actions and no answer: stop now
                    // instead of retrying an empty plan.
                    _runLog?.Log("plan", $"attempt={attempt} reason=empty-intents");
                    return outcome with { FailurePhase = StatusPhase.EmptyPlan };
                }

                if (!IsPlannerFallbackNoop(outcome.Intents))
                {
                    _runLog?.Log(
                        "plan",
                        $"attempt={attempt} intents={outcome.Intents.Count} " +
                        $"types={string.Join(',', outcome.Intents.Select(intent => intent.ActionType))}");
                    return outcome;
                }

                _runLog?.Log("plan", $"attempt={attempt} empty_or_noop");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Per-attempt timeout, not a user stop.
                _runLog?.Log(
                    "plan",
                    $"attempt={attempt} timeout after {PerAttemptTimeout.TotalSeconds:0}s");
            }
            catch (Exception ex) when (!IsRetryable(ex))
            {
                // Non-retryable (auth/model/bad request): terminal immediately,
                // real reason only in the run log for the Details affordance.
                _runLog?.LogException("plan", ex, $"attempt={attempt} retryable=false");
                Debug.WriteLine($"SplashDown planner attempt {attempt} failed (no retry): {ex.Message}");
                return null;
            }
            catch (Exception ex)
            {
                // Transient provider/transport failure: log the real exception and
                // fall through to the bounded next attempt.
                _runLog?.LogException("plan", ex, $"attempt={attempt}");
                Debug.WriteLine($"SplashDown planner attempt {attempt} failed: {ex.Message}");
            }
        }

        _runLog?.Log("plan", "all attempts failed");
        return new PlanOutcome(Array.Empty<ActionIntent>(), null, StatusPhase.ServiceBusy);
    }

    /// <summary>
    /// Only rate limits, server errors and transport faults get another
    /// attempt. Client errors are deterministic and fail fast.
    /// </summary>
    private static bool IsRetryable(Exception exception)
    {
        // Invalid requests (for example an empty user command) would fail the
        // same way every time; do not burn the bounded retry budget on them.
        if (exception is ArgumentException)
        {
            return false;
        }

        return exception switch
        {
            CloudPlannerHttpException http => http.IsRetryable,
            CloudPlannerRateLimitException => true,
            CloudPlannerException planner => !ContainsNonRetryableReason(planner.Message),
            _ => true
        };
    }

    private static bool ContainsNonRetryableReason(string message)
    {
        return message.Contains("not configured", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("API key", StringComparison.OrdinalIgnoreCase) ||
               (message.Contains("model", StringComparison.OrdinalIgnoreCase) &&
                message.Contains("not", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPlannerFallbackNoop(IReadOnlyList<ActionIntent> intents)
    {
        if (intents.Count != 1)
        {
            return false;
        }

        var intent = intents[0];
        return intent is not null &&
               string.Equals(intent.ActionType, "noop", StringComparison.OrdinalIgnoreCase) &&
               string.IsNullOrEmpty(intent.Target) &&
               (intent.Parameters is null || intent.Parameters.Count == 0);
    }

    private async Task<PlanOutcome> PlanAsync(
        string command,
        IReadOnlyList<UIElement>? grounding,
        CapturedFrame before,
        IReadOnlyList<string>? history,
        CancellationToken ct,
        bool enableThinking = false)
    {
        var context = grounding?.ToList() ?? new List<UIElement>();

        // Routers and CloudPlanner expose the full response metadata (including
        // raw model text) through IDetailedCloudPlanner; capability-gated video
        // stays disabled because no video clip is sent.
        if (_planner is IDetailedCloudPlanner detailed)
        {
            var request = new PlannerRequest(
                command,
                context,
                before.PngBytes is { Length: > 0 } ? new[] { before.PngBytes } : Array.Empty<byte[]>(),
                null)
            {
                History = history ?? Array.Empty<string>(),
                EnableThinking = enableThinking,
                FrameX = before.X,
                FrameY = before.Y,
                FrameWidth = before.Width,
                FrameHeight = before.Height
            };
            var response = await detailed.PlanDetailedAsync(request, ct).ConfigureAwait(false);
            return new PlanOutcome(
                response?.Intents ?? Array.Empty<ActionIntent>(),
                response?.RawText);
        }

        var intent = await _planner.PlanAsync(command, context).ConfigureAwait(false);
        return new PlanOutcome(
            intent is null ? Array.Empty<ActionIntent>() : new[] { intent },
            null);
    }

    private sealed record PlanOutcome(
        IReadOnlyList<ActionIntent> Intents,
        string? RawText,
        StatusPhase? FailurePhase = null)
    {
        /// <summary>Natural-language answer text, or null for plans and JSON.</summary>
        public string? AnswerText =>
            Intents.Count == 0 && PlannerText.IsAnswer(RawText)
                ? RawText!.Trim()
                : null;
    }

    private async Task FocusTargetForInputAsync(
        ActionIntent intent,
        IntPtr targetHwnd,
        CancellationToken ct,
        bool skipFocus = false)
    {
        if (skipFocus ||
            targetHwnd == IntPtr.Zero ||
            _windowProvider is not IWindowFocuser focuser ||
            !NeedsTargetFocus(intent))
        {
            return;
        }

        if (_windowProvider is IForegroundWindowSource foregroundSource)
        {
            try
            {
                if (foregroundSource.GetForegroundHwnd() == targetHwnd)
                {
                    return;
                }
            }
            catch
            {
                // Fall through to the focus attempt.
            }
        }

        bool focused;
        try
        {
            focused = focuser.EnsureForeground(targetHwnd);
        }
        catch
        {
            focused = false;
        }

        if (focused)
        {
            _runLog?.Log("focus", $"target={targetHwnd} action={intent.ActionType}");
            await Task.Delay(FocusSettleDelay, ct).ConfigureAwait(false);
        }
    }

    private static bool NeedsTargetFocus(ActionIntent intent)
    {
        if (string.Equals(intent.ActionType, "key_combo", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.IsNullOrWhiteSpace(intent.Target);
    }

    /// <summary>
    /// Win, Win+X, Win+S, Win+A, Win+I, etc. open a shell surface (Start menu,
    /// Quick Link menu, Search, Action Center, Settings). A following action
    /// must leave focus there instead of yanking the old target forward.
    /// </summary>
    private static bool IsShellHotkey(ActionIntent intent)
    {
        if (!string.Equals(
                intent.ActionType?.Trim(),
                "key_combo",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var keys = GetParameter(
                intent.Parameters ?? new Dictionary<string, string>(),
                "keys") ?? intent.Target ?? string.Empty;
        return keys.Trim().StartsWith("win", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Actions that may move the user's active window to another app, so the
    /// orchestrator must re-resolve the capture target afterwards.
    /// </summary>
    private static bool MaySwitchTargetWindow(ActionIntent intent)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action is "launch_app" or "open_url" or "web_search" or "open_file")
        {
            return true;
        }

        if (action == "key_combo")
        {
            var keys = GetParameter(
                    intent.Parameters ?? new Dictionary<string, string>(),
                    "keys")
                ?.Trim()
                .ToLowerInvariant();
            return keys is "enter" or "win+r";
        }

        return false;
    }

    /// <summary>
    /// Launch-style actions always retarget; key combos only retarget when the
    /// foreground window actually changed.
    /// </summary>
    private static bool AlwaysRetargetsAfterAction(ActionIntent intent)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant();
        return action is "launch_app" or "open_url" or "web_search" or "open_file";
    }

    private Task<ActionReceipt> ExecuteAsync(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding,
        CapturedFrame? before,
        CancellationToken ct)
    {
        if (_executor is IUiaControlledActionExecutor uiaControlled)
        {
            var isBrowser = (before is not null &&
                             ActionExecutor.IsBrowserProcess(before.ProcessName)) ||
                            IsViewTargetIntent(intent);
            var canvas = before is { Width: > 0, Height: > 0 } captureFrame
                ? new CanvasRect(
                    captureFrame.X,
                    captureFrame.Y,
                    captureFrame.Width,
                    captureFrame.Height)
                : (CanvasRect?)null;
            return uiaControlled.ExecuteAsync(
                intent,
                grounding,
                canvas,
                !isBrowser,
                ct);
        }

        if (_executor is ICanvasAwareActionExecutor canvasAware &&
            before is { Width: > 0, Height: > 0 } frame)
        {
            return canvasAware.ExecuteAsync(
                intent,
                grounding,
                new CanvasRect(frame.X, frame.Y, frame.Width, frame.Height),
                ct);
        }

        if (_executor is IGroundedActionExecutor grounded)
        {
            return grounded.ExecuteAsync(intent, grounding, ct);
        }

        if (_executor is ICancellableActionExecutor cancellable)
        {
            return cancellable.ExecuteAsync(intent, ct);
        }

        if (_executor is ActionExecutor concrete)
        {
            return concrete.ExecuteAsync(intent, ct);
        }

        return _executor.ExecuteAsync(intent);
    }

    private (CapturedFrame? Frame, IntPtr Hwnd) CaptureTargetWindow(IntPtr preferredHwnd)
    {
        if (preferredHwnd != IntPtr.Zero)
        {
            // Keep capture in sync with the real foreground app: a slow app
            // (Word can take >700ms to load) may come to the front after the
            // target was locked, and photographing the stale target would make
            // the screenshot disagree with the UIA grounding.
            if (TryCaptureForegroundSwitch(preferredHwnd) is { } switched)
            {
                return switched;
            }

            var exact = _windowProvider.CaptureTarget(window =>
                window.Hwnd == preferredHwnd && !_exclusion.IsExcluded(window));
            return (exact, preferredHwnd);
        }

        var eligible = new List<CapturedWindow>();
        try
        {
            var enumerated = _windowProvider.Enumerate();
            if (enumerated is not null)
            {
                eligible.AddRange(enumerated.Where(window =>
                    window is not null && !_exclusion.IsExcluded(window)));
            }
        }
        catch
        {
            // Fall back to CaptureTarget's own selection below.
        }

        var foreground = IntPtr.Zero;
        if (_windowProvider is IForegroundWindowSource foregroundSource)
        {
            try
            {
                foreground = foregroundSource.GetForegroundHwnd();
            }
            catch
            {
                foreground = IntPtr.Zero;
            }
        }

        IEnumerable<CapturedWindow> ordered = foreground != IntPtr.Zero
            ? eligible.OrderBy(window => window.Hwnd == foreground ? 0 : 1)
            : eligible;

        // Never lock onto a tiny/blank capture (for example an 82-byte ghost
        // frame from a cloaked helper window): keep trying the next candidate.
        foreach (var candidate in ordered)
        {
            var exact = _windowProvider.CaptureTarget(window =>
                window.Hwnd == candidate.Hwnd && !_exclusion.IsExcluded(window));
            if (IsUsableTargetFrame(exact))
            {
                return (exact, candidate.Hwnd);
            }
        }

        var frame = _windowProvider.CaptureTarget(window => !_exclusion.IsExcluded(window));
        return IsUsableTargetFrame(frame)
            ? (frame, IntPtr.Zero)
            : (null, IntPtr.Zero);
    }

    /// <summary>
    /// When a different non-excluded window is now in the foreground, capture
    /// it so the screenshot and the grounding always describe the same window.
    /// Returns null (keep the current target) when the foreground window is
    /// excluded, unchanged, or yields an unusable frame.
    /// </summary>
    private (CapturedFrame? Frame, IntPtr Hwnd)? TryCaptureForegroundSwitch(IntPtr currentTarget)
    {
        if (_windowProvider is not IForegroundWindowSource foregroundSource)
        {
            return null;
        }

        IntPtr foreground;
        IReadOnlyList<CapturedWindow> windows;
        try
        {
            foreground = foregroundSource.GetForegroundHwnd();
            if (foreground == IntPtr.Zero || foreground == currentTarget)
            {
                return null;
            }

            windows = _windowProvider.Enumerate() ?? Array.Empty<CapturedWindow>();
        }
        catch
        {
            return null;
        }

        var candidate = windows.FirstOrDefault(window =>
            window is not null &&
            window.Hwnd == foreground &&
            window.Width >= MinUsableTargetWidth &&
            window.Height >= MinUsableTargetHeight &&
            !_exclusion.IsExcluded(window));
        if (candidate is null)
        {
            return null;
        }

        var frame = _windowProvider.CaptureTarget(window =>
            window.Hwnd == foreground && !_exclusion.IsExcluded(window));
        if (!IsUsableTargetFrame(frame))
        {
            return null;
        }

        _runLog?.Log(
            "window",
            $"sync-foreground from=0x{currentTarget.ToInt64():X} to=0x{foreground.ToInt64():X}");
        return (frame, foreground);
    }

    private static bool IsUsableTargetFrame(CapturedFrame? frame)
    {
        return frame is not null &&
               frame.Width >= MinUsableTargetWidth &&
               frame.Height >= MinUsableTargetHeight &&
               frame.PngBytes is { Length: >= MinUsableTargetCaptureBytes };
    }

    private void OnPromptSubmitted(string userCommand)
    {
        if (string.IsNullOrWhiteSpace(userCommand))
        {
            return;
        }

        lock (_sync)
        {
            _pendingPrompts.Enqueue(new QueuedPrompt(userCommand));
        }

        try
        {
            _promptSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Cannot happen with default max count, guarded defensively.
        }
    }

    private static CapturedFrame EmptyFrame()
    {
        return new CapturedFrame(Array.Empty<byte>(), 0, 0, 0, 0, string.Empty);
    }

    private static bool IsCancellation(ExecutionReceipt receipt)
    {
        return receipt.Error?.Contains("Cancelled", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool IsSystemPower(ActionIntent intent)
    {
        return string.Equals(
            intent.ActionType?.Trim(),
            "system_power",
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFocusWindowIntent(ActionIntent intent)
    {
        return string.Equals(
            intent.ActionType?.Trim(),
            "focus_window",
            StringComparison.OrdinalIgnoreCase);
    }

    private bool TryReadFocusedControl(out string name, out string controlType, out string label)
    {
        name = string.Empty;
        controlType = string.Empty;
        label = string.Empty;
        if (_focusedControlReader is null)
        {
            return false;
        }

        try
        {
            var focused = _focusedControlReader();
            if (focused is null)
            {
                return false;
            }

            name = CompactFocusedPart(focused.Value.Name, 42);
            controlType = CompactFocusedPart(
                focused.Value.ControlType.Replace("ControlType.", string.Empty, StringComparison.OrdinalIgnoreCase),
                14);
            label = name.Length == 0
                ? (controlType.Length == 0 ? string.Empty : $"[{controlType}]")
                : controlType.Length == 0
                    ? name
                    : $"{name} [{controlType}]";
            if (label.Length > 64)
            {
                label = label[..64];
            }

            return label.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string CompactFocusedPart(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var compact = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= maxLength ? compact : compact[..maxLength].TrimEnd();
    }

    private static bool IsFocusedControlEchoAction(string actionType)
    {
        return actionType.Equals("click_coords", StringComparison.OrdinalIgnoreCase) ||
               actionType.Equals("click_element", StringComparison.OrdinalIgnoreCase) ||
               actionType.Equals("type_text", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasExplicitGroundedTarget(
        ActionIntent intent,
        IReadOnlyList<UIElement>? groundings)
    {
        return !string.IsNullOrWhiteSpace(intent.Target) &&
               groundings?.Any(element =>
                   element is not null &&
                   string.Equals(element.Id, intent.Target, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static bool ContainsSearchHint(string value)
    {
        return value.Contains("search", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("find", StringComparison.OrdinalIgnoreCase);
    }

    private void OnStopRequested()
    {
        _audioPlayer?.Stop();
        CancellationTokenSource? execution;
        TaskCompletionSource<bool>? confirmation;
        lock (_sync)
        {
            execution = _currentExecutionCts;
            confirmation = _pendingConfirmation;
        }

        try
        {
            execution?.Cancel();
        }
        catch
        {
            // Already disposed.
        }

        confirmation?.TrySetCanceled();
    }

    private void OnConfirmationDecided(bool approved)
    {
        TaskCompletionSource<bool>? pending;
        lock (_sync)
        {
            pending = _pendingConfirmation;
        }

        pending?.TrySetResult(approved);
    }

    private void OnSettingsRequested()
    {
        var status = StatusNarrator.For(StatusPhase.Settings);
        RaiseStatus(status);
        _hudAdapter.SetIdle(status);
    }

    private bool TryDequeuePrompt(out QueuedPrompt queued)
    {
        lock (_sync)
        {
            if (_pendingPrompts.Count > 0)
            {
                queued = _pendingPrompts.Dequeue();
                return true;
            }
        }

        queued = new QueuedPrompt(string.Empty);
        return false;
    }

    /// <summary>
    /// Enqueues captured 16 kHz PCM on the same queue as typed prompts so
    /// voice and text can never run at the same time.
    /// </summary>
    public void SubmitVoiceAudio(byte[] pcm16kBytes)
    {
        if (pcm16kBytes is null || pcm16kBytes.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            _pendingPrompts.Enqueue(new QueuedPrompt(string.Empty, pcm16kBytes.ToArray()));
        }

        try
        {
            _promptSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Guarded defensively; default max count cannot overflow.
        }
    }

    private void RecordReceipt(ExecutionReceipt receipt)
    {
        lock (_receiptsSync)
        {
            _receipts.Add(receipt);
        }

        _runLog?.Log(
            "receipt",
            $"action={receipt.Intent?.ActionType ?? "-"} target={receipt.Intent?.Target ?? "-"} " +
            $"status={receipt.Status} mechanism={receipt.Mechanism ?? "-"} " +
            $"verified={receipt.Verified} blocked={receipt.Blocked} " +
            $"error=\"{receipt.Error ?? string.Empty}\"");

        // Receipt details (action names, mechanism names, errors) are internal.
        // The friendly terminal status is emitted by the prompt pipeline.
        var handlers = ReceiptProduced;
        if (handlers is not null)
        {
            foreach (Action<ExecutionReceipt> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(receipt);
                }
                catch
                {
                    // Subscriber failures must not break orchestration.
                }
            }
        }
    }

    private static ExecutionReceipt CancelledReceipt(ActionIntent intent)
    {
        return new ExecutionReceipt(
            intent,
            ActionStatus.Failed,
            null,
            "Cancelled: stop requested.",
            false);
    }

    private static string? ExtractMechanism(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        const string marker = "Mechanism=";
        var start = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = message.IndexOf(';', start);
        var value = (end < 0 ? message[start..] : message[start..end]).Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private void RaiseStatus(string message)
    {
        var handlers = StatusChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(message);
            }
            catch
            {
                // Status listeners are best-effort.
            }
        }
    }

    private void UnsubscribeHud()
    {
        _hud.PromptSubmitted -= OnPromptSubmitted;
        _hud.StopRequested -= OnStopRequested;
        _hud.ConfirmationDecided -= OnConfirmationDecided;
        _hud.SettingsRequested -= OnSettingsRequested;
    }

    private void LogCapture(string source, CapturedFrame? frame, IntPtr hwnd)
    {
        _runLog?.Log(
            "capture",
            $"source={source} success={frame is not null} hwnd=0x{hwnd.ToInt64():X} " +
            $"bytes={frame?.PngBytes?.Length ?? 0}");
    }

    private Task<IReadOnlyList<UIElement>> GroundOrEmptyAsync(
        CapturedFrame frame,
        CancellationToken ct,
        IntPtr preferredHwnd = default)
    {
        if (frame.PngBytes is null or { Length: 0 })
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<UIElement>>(Array.Empty<UIElement>());
        }

        return _grounding.GroundAsync(ct, preferredHwnd);
    }

    private static string? ResolveTargetName(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding)
    {
        if (grounding is null || string.IsNullOrWhiteSpace(intent.Target))
        {
            return null;
        }

        return grounding
            .Where(element => element is not null)
            .FirstOrDefault(element =>
                (!string.IsNullOrWhiteSpace(element.Id) &&
                 string.Equals(element.Id, intent.Target, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(element.Name) &&
                 string.Equals(element.Name, intent.Target, StringComparison.OrdinalIgnoreCase)))
            ?.Name;
    }

    /// <summary>
    /// True when an intent closes the current window/tab: Alt+F4, Ctrl+W,
    /// Ctrl+Shift+W, a resolved Close/Exit/Quit target, or a confirmation
    /// policy reason about closing a window/tab.
    /// </summary>
    public static bool IsCloseWindowIntent(
        ActionIntent intent,
        string? resolvedTargetName,
        PolicyResult? policy)
    {
        if (intent is null)
        {
            return false;
        }

        if (IsCloseShortcut(intent))
        {
            return true;
        }

        var label = resolvedTargetName?.Trim();
        if (!string.IsNullOrWhiteSpace(label) &&
            (label.Equals("close", StringComparison.OrdinalIgnoreCase) ||
             label.Equals("close window", StringComparison.OrdinalIgnoreCase) ||
             label.Equals("close tab", StringComparison.OrdinalIgnoreCase) ||
             label.Equals("exit", StringComparison.OrdinalIgnoreCase) ||
             label.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
             Regex.IsMatch(
                 label,
                 @"(?<![A-Za-z0-9_])close\s+(?:window|tab)(?![A-Za-z0-9_])",
                 RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
        {
            return true;
        }

        if (policy is { Decision: PolicyDecision.NeedsConfirmation } &&
            !string.IsNullOrWhiteSpace(policy.Reason))
        {
            var reason = policy.Reason;
            var mentionsClose =
                reason.Contains("closing", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("close", StringComparison.OrdinalIgnoreCase);
            var mentionsWindowOrTab =
                reason.Contains("window", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("tab", StringComparison.OrdinalIgnoreCase);
            if (mentionsClose && mentionsWindowOrTab)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when the user's goal explicitly asks to close/exit/quit/shut
    /// down a window or app. Whole-word match so an accidental alt+f4 during a
    /// save/edit/search task never terminates the task as window-closed.
    /// </summary>
    public static bool GoalRequestsWindowClose(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal))
        {
            return false;
        }

        return Regex.IsMatch(
            goal,
            @"\b(?:close|exit|quit|shut\s+down)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Returns true when the user's goal explicitly asks to leave a window or
    /// file visibly open after completion.
    /// </summary>
    public static bool GoalRequestsOpenWindow(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal))
        {
            return false;
        }

        return Regex.IsMatch(
            goal,
            @"\b(?:open|leave\s+open|show|display)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool IsTypeOnlyGoal(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal) ||
            !Regex.IsMatch(
                goal,
                @"\b(?:type|write|enter)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return false;
        }

        return !Regex.IsMatch(
            goal,
            @"\b(?:send|submit|post|publish|ask|click|open|launch|navigate|switch|close|search|save|share)\b|\b(?:press|hit)\s+enter\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string? GetTypeOnlyScopeExitReason(
        LiveToolAction action,
        IReadOnlyList<UIElement>? grounding,
        IReadOnlyList<TaggedElement>? tags)
    {
        if (action.PressEnter)
        {
            return "implicit-enter";
        }

        if (action.Kind == LiveToolActionKind.ExecuteIntent && action.Intent is { } intent)
        {
            var actionType = intent.ActionType?.Trim().ToLowerInvariant();
            if (actionType == "key_combo")
            {
                var keys = (GetParameter(intent.Parameters ?? new Dictionary<string, string>(), "keys") ??
                            intent.Target ?? string.Empty)
                    .Replace(" ", string.Empty, StringComparison.Ordinal)
                    .ToLowerInvariant();
                if (keys is "enter" or "return" or "ctrl+enter" or "control+enter")
                {
                    return "enter-submit";
                }

                if (keys is "ctrl+t" or "control+t")
                {
                    return "new-tab";
                }

                if (IsCloseShortcut(intent))
                {
                    return "close-window-or-tab";
                }
            }

            if (actionType is "click_element" or "click_tag" or "click_coords")
            {
                var label = ResolveTargetName(intent, grounding) ?? intent.Target ?? string.Empty;
                if (Regex.IsMatch(
                        label,
                        @"\b(?:send|submit|post|publish|ask)\b|\bnew\s+tab\b|\bclose\s+(?:tab|window)\b",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    return "submit-or-navigate-control";
                }
            }
        }

        if (action.Kind == LiveToolActionKind.ClickTag && action.Tag is { } tag)
        {
            var label = tags?.FirstOrDefault(item => item.Tag == tag)?.Element?.Name ?? string.Empty;
            if (Regex.IsMatch(
                    label,
                    @"\b(?:send|submit|post|publish|ask)\b|\bnew\s+tab\b|\bclose\s+(?:tab|window)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return "submit-or-navigate-control";
            }
        }

        return null;
    }

    private static bool IsCloseShortcut(ActionIntent intent)
    {
        if (!string.Equals(
                intent.ActionType?.Trim(),
                "key_combo",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rawKeys = GetParameter(
                intent.Parameters ?? new Dictionary<string, string>(),
                "keys") ??
            intent.Target ??
            string.Empty;
        var tokens = rawKeys
            .ToLowerInvariant()
            .Split(
                ['+', ',', ' '],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => token == "control" ? "ctrl" : token)
            .OrderBy(token => token, StringComparer.Ordinal)
            .ToArray();
        return string.Join('+', tokens) is "alt+f4" or "ctrl+w" or "ctrl+shift+w";
    }

    private bool IsTargetWindowGone(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var windows = _windowProvider.Enumerate();
            return windows is null ||
                   !windows.Any(window =>
                       window is not null &&
                       window.Hwnd == targetHwnd &&
                       !_exclusion.IsExcluded(window));
        }
        catch
        {
            return false;
        }
    }

    private bool HasOtherUsableWindow(IntPtr excludedHwnd)
    {
        try
        {
            var windows = _windowProvider.Enumerate();
            return windows is not null &&
                   windows.Any(window =>
                       window is not null &&
                       window.Hwnd != excludedHwnd &&
                       !_exclusion.IsExcluded(window) &&
                       window.Width >= MinUsableTargetWidth &&
                       window.Height >= MinUsableTargetHeight);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsMultiStepGoal(string? goal, TaskDifficulty? difficulty = null)
    {
        if (difficulty == TaskDifficulty.Hard)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(goal))
        {
            return false;
        }

        return goal.Contains("multi-step", StringComparison.OrdinalIgnoreCase) ||
               goal.Contains(HardGoalGuidance, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when a goal can begin from an empty desktop with no capturable
    /// window: pure greetings/questions, or requests that clearly launch/open
    /// an app or shell action. Clicking/typing on an existing screen still
    /// requires a window.
    /// </summary>
    public static bool CanStartWithoutWindow(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal))
        {
            return false;
        }

        var text = goal.Trim();
        if (IsPureGreetingOrQuestion(text))
        {
            return true;
        }

        // File/folder/plain-text commands can start without a visible window
        // because the file_agent specialist handles them off-screen.
        var lower = text.ToLowerInvariant();
        if (lower.Contains("folder") || lower.Contains("directory") ||
            lower.Contains("move ") || lower.Contains("rename ") ||
            lower.Contains(".txt") || lower.Contains(".md") ||
            lower.Contains(".csv") || lower.Contains("downloads") ||
            lower.Contains("documents") || lower.Contains("desktop") ||
            lower.Contains("pictures") || lower.Contains(".docx") ||
            lower.Contains(".xlsx") || lower.Contains(".pptx") ||
            lower.Contains(".pdf") || lower.Contains(".rtf") ||
            lower.Contains(".png") || lower.Contains(".jpg") ||
            lower.Contains(".jpeg") || lower.Contains(".webp") ||
            lower.Contains(".bmp") || lower.Contains("convert ") ||
            lower.Contains("resize "))
        {
            return true;
        }

        var hasLaunchVerb = DesktopStartVerbRegex.IsMatch(text);
        var mentionsKnownApp = KnownDesktopAppRegex.IsMatch(text);
        var hasScreenInteraction = ScreenInteractionVerbRegex.IsMatch(text);
        if (hasScreenInteraction)
        {
            return hasLaunchVerb;
        }

        return hasLaunchVerb || mentionsKnownApp;
    }

    /// <summary>
    /// Carries the delivered click point from the execution receipt into the
    /// verification intent so UIA focus can be checked against it.
    /// </summary>
    private static string DescribeTarget(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding)
    {
        if (grounding is null || string.IsNullOrWhiteSpace(intent.Target))
        {
            return "-";
        }

        var match = grounding.FirstOrDefault(element =>
            element is not null &&
            (string.Equals(element.Id, intent.Target, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(element.Name, intent.Target, StringComparison.OrdinalIgnoreCase)));
        if (match is null)
        {
            return "-";
        }

        var name = string.IsNullOrWhiteSpace(match.Name) ? "-" : match.Name;
        return $"{name} [{match.ControlType}]";
    }

    /// <summary>
    /// SafetyPolicy with dialog context: the resolved UIA name for an opaque
    /// intent target plus every visible element name (for active leave/confirm
    /// dialogs). Falls back to the plain contract for other implementations.
    /// </summary>
    private PolicyResult EvaluateSafetyPolicy(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding)
    {
        if (_safetyPolicy is not SafetyPolicy dialogAware)
        {
            return _safetyPolicy.Evaluate(intent);
        }

        var resolvedTargetName = grounding?
            .Where(element => element is not null)
            .FirstOrDefault(element =>
                (!string.IsNullOrWhiteSpace(element.Id) &&
                 string.Equals(element.Id, intent.Target, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(element.Name) &&
                 string.Equals(element.Name, intent.Target, StringComparison.OrdinalIgnoreCase)))
            ?.Name;

        var visibleTextHints = grounding?
            .Where(element => element is not null && !string.IsNullOrWhiteSpace(element.Name))
            .Select(element => element.Name!)
            .Take(80)
            .ToList();

        return dialogAware.Evaluate(intent, resolvedTargetName, visibleTextHints);
    }

    /// <summary>
    /// True for a blind normalized click inside the top-right Windows caption
    /// zone (last 60px wide, top 40px tall), where the Close (×) button lives.
    /// </summary>
    private static bool IsTopRightCloseClick(ActionIntent intent, CapturedFrame? before)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant();
        if (action is not ("click_coords" or "vision_click"))
        {
            return false;
        }

        if (before is null || before.Width < 200 || before.Height < 150)
        {
            return false;
        }

        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        if (!double.TryParse(
                GetParameter(parameters, "x"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var x) ||
            !double.TryParse(
                GetParameter(parameters, "y"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var y))
        {
            return false;
        }

        if (!double.IsFinite(x) ||
            !double.IsFinite(y) ||
            x < 0 ||
            x > 1 ||
            y < 0 ||
            y > 1)
        {
            return false;
        }

        var localX = x * before.Width;
        var localY = y * before.Height;
        return localY <= 40 && localX >= before.Width - 60;
    }

    private static ActionIntent EnrichVerificationIntent(
        ActionIntent intent,
        string? executionMessage)
    {
        if (string.IsNullOrWhiteSpace(executionMessage))
        {
            return intent;
        }

        var match = Regex.Match(
            executionMessage,
            @"Clicked at\s+(-?\d+)\s*,\s*(-?\d+)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return intent;
        }

        var parameters = intent.Parameters is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(intent.Parameters);
        parameters["clickedX"] = match.Groups[1].Value;
        parameters["clickedY"] = match.Groups[2].Value;
        return intent with { Parameters = parameters };
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    /// <summary>
    /// Rich history entry for the Judge: names the app, the typed text or the
    /// clicked control so later verification does not redo completed steps.
    /// </summary>
    private static string DescribeHistoryEntry(
        ActionIntent intent,
        ExecutionReceipt receipt,
        CapturedFrame? frame,
        IReadOnlyList<UIElement>? grounding)
    {
        var processName = string.IsNullOrWhiteSpace(frame?.ProcessName)
            ? "unknown"
            : frame.ProcessName;
        var actionType = intent.ActionType ?? "action";
        var parameters = intent.Parameters ?? new Dictionary<string, string>();

        if (actionType.Contains("type", StringComparison.OrdinalIgnoreCase) ||
            actionType.Contains("input", StringComparison.OrdinalIgnoreCase))
        {
            var text = GetParameter(parameters, "text") ?? intent.Target ?? string.Empty;
            var verified = receipt.Verified ? " (verified)" : string.Empty;
            return $"{actionType} in {processName}: \"{Truncate(text, 80)}\"{verified}";
        }

        if (actionType.Contains("click", StringComparison.OrdinalIgnoreCase))
        {
            var targetName = grounding?.FirstOrDefault(element =>
                element is not null &&
                string.Equals(element.Id, intent.Target, StringComparison.OrdinalIgnoreCase))?.Name;
            return string.IsNullOrWhiteSpace(targetName)
                ? $"{actionType} {intent.Target} in {processName}"
                : $"{actionType} {intent.Target} ({targetName}) in {processName}";
        }

        return $"{actionType} {intent.Target} in {processName}";
    }

    private static string FormatTargetLabel(string? name, string? stateSummary)
    {
        var compactName = Truncate(name?.Trim(), 36);
        var compactState = Truncate(stateSummary?.Trim(), 20);
        if (compactName.Length == 0)
        {
            return compactState.Length == 0 ? "<unnamed>" : compactState;
        }

        return compactState.Length == 0
            ? $"\"{compactName}\""
            : $"\"{compactName}\" [{compactState}]";
    }
}
