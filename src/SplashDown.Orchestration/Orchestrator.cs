using System.Diagnostics;
using SplashDown.Automation;
using SplashDown.Cloud;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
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

    private const int MaxPlannerAttempts = 2;

    private readonly object _sync = new();
    private readonly object _receiptsSync = new();
    private readonly Queue<string> _pendingPrompts = new();
    private readonly SemaphoreSlim _promptSignal = new(0);
    private readonly List<ExecutionReceipt> _receipts = new();

    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _currentExecutionCts;
    private TaskCompletionSource<bool>? _pendingConfirmation;
    private Task? _loopTask;
    private bool _started;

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
        ILocalIntentRouter? localRouter = null)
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

            while (TryDequeuePrompt(out var command))
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await ProcessPromptAsync(command, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ProcessPromptAsync(string command, CancellationToken loopCt)
    {
        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(loopCt);
        lock (_sync)
        {
            _currentExecutionCts = executionCts;
        }

        var ct = executionCts.Token;
        var terminalHandled = false;

        try
        {
            ct.ThrowIfCancellationRequested();

            IReadOnlyList<ActionIntent> intents;
            CapturedFrame before;
            var targetHwnd = IntPtr.Zero;

            if (_localRouter.TryRoute(command, out var localIntents) && localIntents.Count > 0)
            {
                // Local-first: a known simple directive never calls the cloud
                // planner, so it works offline. It still goes through the
                // mandatory SafetyPolicy gate and execute/settle/verify pipeline.
                intents = localIntents;

                // Best-effort baseline capture for verification; local commands
                // must not be blocked by a missing target window.
                var (captured, hwnd) = CaptureTargetWindow(IntPtr.Zero);
                before = captured ?? EmptyFrame();
                targetHwnd = hwnd;

                var working = StatusNarrator.For(StatusPhase.Execute);
                _hudAdapter.SetRunning(working);
                RaiseStatus(working);
            }
            else
            {
                if (!IsPlannerAvailable)
                {
                    // Fail fast: missing key is terminal for this command, not a
                    // retry loop. The pill stays usable for later commands.
                    terminalHandled = true;
                    var noKey = StatusNarrator.For(StatusPhase.NoKey);
                    RaiseStatus(noKey);
                    _hudAdapter.SetIdle(noKey);
                    return;
                }

                var looking = StatusNarrator.For(StatusPhase.Capture);
                _hudAdapter.SetRunning(looking);
                RaiseStatus(looking);

                var (captured, hwnd) = CaptureTargetWindow(IntPtr.Zero);
                if (captured is null)
                {
                    terminalHandled = true;
                    var cannotSee = StatusNarrator.For(StatusPhase.CannotSeeWindow);
                    RaiseStatus(cannotSee);
                    _hudAdapter.SetIdle(cannotSee);
                    return;
                }

                before = captured;
                targetHwnd = hwnd;
                ct.ThrowIfCancellationRequested();

                var ground = StatusNarrator.For(StatusPhase.Ground);
                _hudAdapter.SetRunning(ground);
                RaiseStatus(ground);
                var groundings = await _grounding.GroundAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var thinking = StatusNarrator.For(StatusPhase.Plan);
                _hudAdapter.SetRunning(thinking);
                RaiseStatus(thinking);
                var planned = await PlanWithBoundedRetryAsync(command, groundings, before, ct)
                    .ConfigureAwait(false);
                if (planned is null)
                {
                    terminalHandled = true;
                    var transient = StatusNarrator.For(StatusPhase.TransientFailure);
                    RaiseStatus(transient);
                    _hudAdapter.SetIdle(transient);
                    return;
                }

                intents = planned;
            }

            if (intents.Count == 0)
            {
                terminalHandled = true;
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

                var receipt = await ProcessIntentAsync(intent, before, targetHwnd, ct).ConfigureAwait(false);
                if (receipt is null)
                {
                    terminalHandled = true;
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
                            : StatusNarrator.For(StatusPhase.TransientFailure);
                    RaiseStatus(friendly);
                    _hudAdapter.SetIdle(friendly);
                    return;
                }
            }

            terminalHandled = true;
            var done = StatusNarrator.For(StatusPhase.Success);
            RaiseStatus(done);
            _hudAdapter.SetIdle(done);
        }
        catch (OperationCanceledException) when (executionCts.IsCancellationRequested)
        {
            terminalHandled = true;
            var stopped = StatusNarrator.For(StatusPhase.Stopped);
            RaiseStatus(stopped);
            _hudAdapter.SetIdle(stopped);
        }
        catch (Exception ex)
        {
            // Keep details in the local debug log; never surface them to the HUD.
            Debug.WriteLine($"SplashDown orchestration failed: {ex}");
            terminalHandled = true;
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

    private async Task<ExecutionReceipt?> ProcessIntentAsync(
        ActionIntent intent,
        CapturedFrame before,
        IntPtr targetHwnd,
        CancellationToken ct)
    {
        PolicyResult policy;
        try
        {
            // Hard gate: every intent goes through SafetyPolicy before execution.
            policy = _safetyPolicy.Evaluate(intent);
        }
        catch (Exception ex)
        {
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                $"Safety evaluation failed: {ex.Message}",
                false);
        }

        if (policy is null)
        {
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                "Safety policy returned no decision.",
                false);
        }

        if (policy.Decision == PolicyDecision.Blocked)
        {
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

            bool? approved;
            try
            {
                approved = await RequestConfirmationAsync(description, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return CancelledReceipt(intent);
            }

            if (approved is null)
            {
                return CancelledReceipt(intent);
            }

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

        ActionReceipt actionReceipt;
        try
        {
            var working = StatusNarrator.For(StatusPhase.Execute);
            _hudAdapter.SetRunning(working);
            RaiseStatus(working);
            actionReceipt = await ExecuteAsync(intent, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return CancelledReceipt(intent);
        }
        catch (Exception ex)
        {
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                $"Execution error: {ex.Message}",
                false);
        }

        if (actionReceipt is null)
        {
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                null,
                "Executor returned no receipt.",
                false);
        }

        var mechanism = ExtractMechanism(actionReceipt.Message);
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

        ScreenObservation? observation = null;
        try
        {
            var checking = StatusNarrator.For(StatusPhase.Settle);
            _hudAdapter.SetRunning(checking);
            RaiseStatus(checking);
            observation = await _settleWatcher.WatchAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return CancelledReceipt(intent);
        }
        catch (Exception ex)
        {
            return new ExecutionReceipt(
                intent,
                ActionStatus.Failed,
                mechanism,
                $"Settle watcher failed: {ex.Message}",
                false);
        }

        var settled = observation?.Status is ScreenStatus.Settled or ScreenStatus.NoChange;

        ct.ThrowIfCancellationRequested();

        var verifying = StatusNarrator.For(StatusPhase.Verify);
        _hudAdapter.SetRunning(verifying, 1);
        RaiseStatus(verifying);
        var after = CaptureTargetWindow(targetHwnd).Frame;

        // Local commands may not have a capturable target window; still run the
        // verification step against the same baseline instead of skipping it.
        if (before.PngBytes is null or { Length: 0 })
        {
            after = before;
        }

        VerificationResult verification;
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
                    .VerifyAsync(before, after, intent)
                    .ConfigureAwait(false)
                    ?? new VerificationResult(false, "Verification returned no result.");
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return CancelledReceipt(intent);
            }
            catch (Exception ex)
            {
                verification = new VerificationResult(false, $"Verification error: {ex.Message}");
            }
        }

        string? error = null;
        if (!verification.Success)
        {
            error = string.IsNullOrWhiteSpace(verification.Reason)
                ? "Verification failed."
                : verification.Reason;
        }
        else if (!settled)
        {
            error = $"Screen did not settle ({observation?.Status}).";
        }

        return new ExecutionReceipt(
            intent,
            ActionStatus.Success,
            mechanism,
            error,
            verification.Success);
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

    private async Task<IReadOnlyList<ActionIntent>?> PlanWithBoundedRetryAsync(
        string command,
        IReadOnlyList<UIElement>? grounding,
        CapturedFrame before,
        CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxPlannerAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var planned = await PlanAsync(command, grounding, before, ct).ConfigureAwait(false);
                if (planned.Count > 0 && !IsPlannerFallbackNoop(planned))
                {
                    return planned;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Transient provider/transport failure: fall through to the
                // bounded next attempt. Internal details never reach the HUD.
                Debug.WriteLine($"SplashDown planner attempt {attempt} failed: {ex.Message}");
            }
        }

        return null;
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

    private async Task<IReadOnlyList<ActionIntent>> PlanAsync(
        string command,
        IReadOnlyList<UIElement>? grounding,
        CapturedFrame before,
        CancellationToken ct)
    {
        var context = grounding?.ToList() ?? new List<UIElement>();

        // ProviderRouter (and the CloudPlanner facade around it) accepts the
        // captured screenshot through PlannerRequest; capability-gated video is
        // owned by the router and stays disabled because no video clip is sent.
        var router = _planner as ProviderRouter ?? (_planner as CloudPlanner)?.Router;
        if (router is not null)
        {
            var request = new PlannerRequest(
                command,
                context,
                new[] { before.PngBytes },
                null);
            var response = await router.PlanDetailedAsync(request, ct).ConfigureAwait(false);
            return response?.Intents ?? Array.Empty<ActionIntent>();
        }

        var intent = await _planner.PlanAsync(command, context).ConfigureAwait(false);
        return intent is null ? Array.Empty<ActionIntent>() : new[] { intent };
    }

    private Task<ActionReceipt> ExecuteAsync(ActionIntent intent, CancellationToken ct)
    {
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

        var hwnd = IntPtr.Zero;
        if (eligible.Count > 0)
        {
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

            var target = foreground != IntPtr.Zero
                ? eligible.FirstOrDefault(window => window.Hwnd == foreground)
                : null;
            target ??= eligible[0];
            hwnd = target.Hwnd;

            var exact = _windowProvider.CaptureTarget(window =>
                window.Hwnd == hwnd && !_exclusion.IsExcluded(window));
            if (exact is not null)
            {
                return (exact, hwnd);
            }
        }

        var frame = _windowProvider.CaptureTarget(window => !_exclusion.IsExcluded(window));
        return (frame, hwnd);
    }

    private void OnPromptSubmitted(string userCommand)
    {
        if (string.IsNullOrWhiteSpace(userCommand))
        {
            return;
        }

        lock (_sync)
        {
            _pendingPrompts.Enqueue(userCommand);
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

    private void OnStopRequested()
    {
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

    private bool TryDequeuePrompt(out string command)
    {
        lock (_sync)
        {
            if (_pendingPrompts.Count > 0)
            {
                command = _pendingPrompts.Dequeue();
                return true;
            }
        }

        command = string.Empty;
        return false;
    }

    private void RecordReceipt(ExecutionReceipt receipt)
    {
        lock (_receiptsSync)
        {
            _receipts.Add(receipt);
        }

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
}
