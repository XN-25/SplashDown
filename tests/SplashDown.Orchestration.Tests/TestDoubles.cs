using SplashDown.Cloud;
using SplashDown.Cloud.Decisions;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Screen;

namespace SplashDown.Orchestration.Tests;

internal static class TestData
{
    public static BoundingBox Box(double x = 0, double y = 0, double width = 100, double height = 30)
    {
        return new BoundingBox { X = x, Y = y, Width = width, Height = height };
    }

    public static CapturedWindow Window(
        int hwnd = 42,
        string processName = "notepad.exe",
        string title = "Notes",
        int width = 640,
        int height = 480)
    {
        return new CapturedWindow(new IntPtr(hwnd), processName, title, 10, 20, width, height);
    }

    public static CapturedFrame Frame(
        byte[] bytes,
        string processName = "notepad.exe",
        int width = 640,
        int height = 480)
    {
        // The orchestrator rejects ghost captures (< 1024 bytes), so test
        // frames carry a minimum usable payload while keeping the caller's
        // leading bytes for identity assertions.
        var payload = bytes;
        if (payload.Length < 1024)
        {
            payload = new byte[1024];
            bytes.CopyTo(payload, 0);
        }

        return new CapturedFrame(payload, 10, 20, width, height, processName);
    }

    public static ActionIntent ClickIntent(string target = "btn-save")
    {
        return new ActionIntent
        {
            ActionType = "click",
            Target = target,
            Parameters = new Dictionary<string, string> { ["elementId"] = target }
        };
    }
}

internal sealed class FakeHud : IHud
{
    public event Action<string>? PromptSubmitted;
    public event Action? StopRequested;
    public event Action<bool>? ConfirmationDecided;
    public event Action? SettingsRequested;

    public List<string> Statuses { get; } = [];
    public List<string> IdleStatuses { get; } = [];
    public List<string> RunningSteps { get; } = [];
    public List<double> ProgressValues { get; } = [];
    public List<string> Confirmations { get; } = [];
    public List<string> Results { get; } = [];
    public string? LastAnswer { get; private set; }

    public event Action<string>? IdleStatusSet;

    public TaskCompletionSource<string> ConfirmationShown { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void RaisePrompt(string command) => PromptSubmitted?.Invoke(command);

    public void RaiseStop() => StopRequested?.Invoke();

    public void RaiseConfirmation(bool approved) => ConfirmationDecided?.Invoke(approved);

    public void RaiseSettings() => SettingsRequested?.Invoke();

    public void ShowConfirmation(string description)
    {
        Confirmations.Add(description);
        ConfirmationShown.TrySetResult(description);
    }

    public void SetStatus(string text) => Statuses.Add(text);

    public void SetIdle(string text)
    {
        IdleStatuses.Add(text);
        IdleStatusSet?.Invoke(text);
    }

    public void SetRunning(string step, double? progress = null)
    {
        RunningSteps.Add(step);
        if (progress.HasValue)
        {
            ProgressValues.Add(progress.Value);
        }
    }

    public void SetProgress(double progress) => ProgressValues.Add(progress);

    public void ShowResult(string text)
    {
        LastAnswer = text;
        Results.Add(text);
    }
}

internal sealed class FakeWindowProvider : IWindowProvider
{
    private readonly Queue<CapturedFrame?> _frames;
    private readonly List<string>? _log;

    public FakeWindowProvider(
        IEnumerable<CapturedWindow>? windows,
        IEnumerable<CapturedFrame?> frames,
        List<string>? log = null)
    {
        Windows = windows?.ToList() ?? [];
        _frames = new Queue<CapturedFrame?>(frames);
        _log = log;
    }

    public List<CapturedWindow> Windows { get; }
    public List<Func<CapturedWindow, bool>> Filters { get; } = [];

    public IReadOnlyList<CapturedWindow> Enumerate() => Windows.ToList();

    public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        Filters.Add(filter);
        _log?.Add("capture");

        if (Windows.Count > 0 && !Windows.Any(window => filter(window)))
        {
            return null;
        }

        return _frames.Count > 0 ? _frames.Dequeue() : null;
    }
}

internal sealed class FakeGrounding : IGroundingService
{
    private readonly List<string>? _log;

    public FakeGrounding(IEnumerable<UIElement>? elements = null, List<string>? log = null)
    {
        Elements = elements?.ToList() ?? [];
        _log = log;
    }

    public List<UIElement> Elements { get; }
    public int Calls { get; private set; }
    public Func<CancellationToken, Task>? BeforeGroundAsync { get; set; }

    public async Task<IReadOnlyList<UIElement>> GroundAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _log?.Add("ground");
        Calls++;
        if (BeforeGroundAsync is not null)
        {
            await BeforeGroundAsync(ct).ConfigureAwait(false);
        }

        return Elements;
    }
}

internal sealed class FakePlanner : ICloudPlanner, IPlannerAvailability
{
    private readonly List<string>? _log;

    public FakePlanner(
        ActionIntent intent,
        List<string>? log = null,
        bool isAvailable = true,
        Func<string, List<UIElement>, Task<ActionIntent>>? handler = null)
    {
        Intent = intent;
        _log = log;
        IsAvailable = isAvailable;
        Handler = handler;
    }

    public ActionIntent Intent { get; set; }
    public bool IsAvailable { get; set; }
    public Func<string, List<UIElement>, Task<ActionIntent>>? Handler { get; set; }
    public List<string> Commands { get; } = [];
    public int Calls { get; private set; }
    public List<UIElement>? LastContext { get; private set; }

    public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
    {
        _log?.Add("plan");
        Calls++;
        Commands.Add(userCommand);
        LastContext = context;

        if (Handler is not null)
        {
            return Handler(userCommand, context);
        }

        return Task.FromResult(Intent);
    }
}

internal sealed class FakeFileLookup : IFileLookup
{
    public List<(string Folder, string Query)> Calls { get; } = [];
    public List<FileLookupEntry> Results { get; set; } = [];
    public Exception? Exception { get; set; }

    public IReadOnlyList<FileLookupEntry> Find(string folder, string query)
    {
        Calls.Add((folder, query));
        if (Exception is not null)
        {
            throw Exception;
        }

        return Results;
    }
}

internal sealed class FakeSafety : ISafetyPolicy
{
    private readonly List<string>? _log;

    public FakeSafety(PolicyResult? result = null, List<string>? log = null)
    {
        Result = result ?? new PolicyResult { Decision = PolicyDecision.Allowed, Reason = "Allowed." };
        _log = log;
    }

    public PolicyResult Result { get; set; }
    public List<ActionIntent> Evaluated { get; } = [];

    public PolicyResult Evaluate(ActionIntent intent)
    {
        _log?.Add("safety");
        Evaluated.Add(intent);
        return Result;
    }
}

internal sealed class FakeExecutor : ICancellableActionExecutor
{
    private readonly List<string>? _log;

    public FakeExecutor(
        ActionReceipt? receipt = null,
        Func<ActionIntent, CancellationToken, Task<ActionReceipt>>? handler = null,
        List<string>? log = null)
    {
        Receipt = receipt ?? new ActionReceipt
        {
            Status = ActionStatus.Success,
            Message = "Mechanism=Test; ok"
        };
        Handler = handler;
        _log = log;
    }

    public ActionReceipt Receipt { get; set; }
    public Func<ActionIntent, CancellationToken, Task<ActionReceipt>>? Handler { get; set; }
    public List<ActionIntent> Executed { get; } = [];
    public TaskCompletionSource<ActionIntent> ExecutionStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<ActionReceipt> ExecuteAsync(ActionIntent intent, CancellationToken ct)
    {
        _log?.Add("execute");
        Executed.Add(intent);
        ExecutionStarted.TrySetResult(intent);

        if (Handler is not null)
        {
            return await Handler(intent, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        return Receipt;
    }

    public Task<ActionReceipt> ExecuteAsync(ActionIntent intent)
    {
        return ExecuteAsync(intent, CancellationToken.None);
    }
}

internal sealed class FakeSettleWatcher : ISettleWatcher
{
    private readonly List<string>? _log;

    public FakeSettleWatcher(ScreenObservation? observation = null, List<string>? log = null)
    {
        Observation = observation ?? new ScreenObservation
        {
            Status = ScreenStatus.Settled,
            ElapsedMs = 25,
            Note = "Settled."
        };
        _log = log;
    }

    public ScreenObservation Observation { get; set; }
    public int Calls { get; private set; }

    public Task<ScreenObservation> WatchAsync()
    {
        _log?.Add("settle");
        Calls++;
        return Task.FromResult(Observation);
    }
}

internal sealed class FakeVerificationService : IVerificationService
{
    private readonly List<string>? _log;

    public FakeVerificationService(VerificationResult? result = null, List<string>? log = null)
    {
        Result = result ?? new VerificationResult(true, "Verified.");
        _log = log;
    }

    public VerificationResult Result { get; set; }
    public List<(CapturedFrame Before, CapturedFrame After, ActionIntent Intent)> Calls { get; } = [];

    public Task<VerificationResult> VerifyAsync(
        CapturedFrame before,
        CapturedFrame after,
        ActionIntent intent)
    {
        _log?.Add("verify");
        Calls.Add((before, after, intent));
        return Task.FromResult(Result);
    }
}

internal sealed class FakeRunLog : IRunLog
{
    private readonly List<string> _secrets = [];

    public List<string> Lines { get; } = [];
    public List<string> ExceptionLines { get; } = [];
    public string? LastRawResponse { get; private set; }
    public string? LastError { get; private set; }

    public void RegisterSecret(string? secret)
    {
        if (!string.IsNullOrWhiteSpace(secret))
        {
            _secrets.Add(secret.Trim());
        }
    }

    public void Log(string phase, string message)
    {
        Lines.Add($"[{phase}] {Redact(message)}");
    }

    public void LogException(string phase, Exception exception, string? context = null)
    {
        var detail = $"{exception.GetType().Name}: {exception.Message}";
        LastError = Redact(detail);
        ExceptionLines.Add(LastError);
        Lines.Add($"[{phase}] exception: {LastError} ({context})");
    }

    public void LogRawResponse(string provider, string model, string? rawText)
    {
        var raw = rawText ?? string.Empty;
        LastRawResponse = Redact(raw.Length > 2000 ? raw[..2000] + "…" : raw);
        Lines.Add($"[response] provider={provider} model={model} raw={LastRawResponse}");
    }

    public string ReadTail(int maxLines = 50)
    {
        var start = Math.Max(0, Lines.Count - maxLines);
        return string.Join(Environment.NewLine, Lines.Skip(start));
    }

    private string Redact(string value)
    {
        foreach (var secret in _secrets)
        {
            value = value.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }

        return value;
    }
}

internal sealed class FakeGoalJudge : IGoalJudge
{
    private readonly Queue<GoalJudgment>? _judgments;
    private readonly Func<int, string, IReadOnlyList<string>?, GoalJudgment>? _responder;
    private GoalJudgment _default;

    public FakeGoalJudge(params GoalJudgment[] judgments)
    {
        _default = new GoalJudgment(true, 1d, 0.9d, "Achieved.", WasEvaluated: true);
        _judgments = judgments.Length == 0 ? null : new Queue<GoalJudgment>(judgments);
        if (_judgments is null && judgments.Length == 0)
        {
            _judgments = new Queue<GoalJudgment>([_default]);
        }
    }

    public FakeGoalJudge(Func<int, string, IReadOnlyList<string>?, GoalJudgment> responder)
    {
        _responder = responder;
        _default = new GoalJudgment(true, 1d, 0.9d, "Achieved.", WasEvaluated: true);
    }

    public List<(string Goal, byte[] Before, byte[] After, IReadOnlyList<string> History, string? AssistantAnswer)> Calls { get; } = [];

    public List<IReadOnlyList<JudgeEvidenceFrame>> MilestoneCalls { get; } = [];

    public int CallsCount => Calls.Count;

    public Task<GoalJudgment> VerifyGoalAsync(
        string goal,
        byte[] beforeImage,
        byte[] afterImage,
        IReadOnlyList<string>? history,
        IReadOnlyList<JudgeEvidenceFrame>? milestoneFrames,
        CancellationToken ct = default,
        string? assistantAnswer = null)
    {
        MilestoneCalls.Add(
            milestoneFrames?.ToList() ?? new List<JudgeEvidenceFrame>());
        return VerifyGoalAsync(goal, beforeImage, afterImage, history, ct, assistantAnswer);
    }

    public Task<GoalJudgment> VerifyGoalAsync(
        string goal,
        byte[] beforeImage,
        byte[] afterImage,
        IReadOnlyList<string>? history,
        CancellationToken ct = default,
        string? assistantAnswer = null)
    {
        ct.ThrowIfCancellationRequested();
        Calls.Add((goal, beforeImage, afterImage, history?.ToArray() ?? Array.Empty<string>(), assistantAnswer));

        if (_responder is not null)
        {
            return Task.FromResult(_responder(Calls.Count, goal, history));
        }

        if (_judgments is { Count: > 0 })
        {
            var next = _judgments.Count > 1 ? _judgments.Dequeue() : _judgments.Peek();
            return Task.FromResult(next);
        }

        return Task.FromResult(_default);
    }

    public Task<TaskDifficulty> ClassifyDifficultyAsync(
        string goal,
        byte[] frameImage,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ClassifiedGoals.Add(goal);
        if (ClassifyHandler is not null)
        {
            return ClassifyHandler(goal, frameImage, ct);
        }

        return Task.FromResult(Difficulty);
    }

    public Func<string, byte[], CancellationToken, Task<TaskDifficulty>>? ClassifyHandler { get; set; }

    public TaskDifficulty Difficulty { get; set; } = TaskDifficulty.Simple;

    public List<string> ClassifiedGoals { get; } = [];
}

internal sealed class FakeRescuePlanner : IRescuePlanner
{
    private readonly Queue<PlannerResponse> _responses;

    public FakeRescuePlanner(params PlannerResponse[] responses)
    {
        _responses = new Queue<PlannerResponse>(
            responses.Length == 0
                ? new[]
                {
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
                        null)
                }
                : responses);
    }

    public bool IsAvailable { get; set; } = true;

    public List<RescueRequest> Requests { get; } = [];

    public Task<PlannerResponse> PlanRescueAsync(RescueRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Requests.Add(request);
        var response = _responses.Count > 1 ? _responses.Dequeue() : _responses.Peek();
        return Task.FromResult(response);
    }
}

internal sealed class FakeUiaStateProbe : IUiaStateProbe
{
    private readonly Func<byte[], IReadOnlyList<UIElement>> _reader;

    public FakeUiaStateProbe(Func<byte[], IReadOnlyList<UIElement>> reader)
    {
        _reader = reader;
    }

    public IReadOnlyList<UIElement> Read(byte[] pngBytes) => _reader(pngBytes);
}

internal sealed class FakeUiaTextReader : IUiaTextReader
{
    private readonly string? _text;
    private readonly BoundingBox? _bounds;

    public FakeUiaTextReader(string? text, BoundingBox? bounds = null)
    {
        _text = text;
        _bounds = bounds;
    }

    public bool TryReadFocusedText(out string text)
    {
        text = _text ?? string.Empty;
        return _text is not null;
    }

    public bool TryReadFocusedBounds(out BoundingBox bounds)
    {
        bounds = _bounds ?? new BoundingBox();
        return _bounds is not null;
    }
}
