using System.Diagnostics;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Automation;

/// <summary>
/// Optional executor capability: the orchestrator supplies the grounded
/// element map so an intent target can be resolved to a real UI element
/// (id, then name, then control type) instead of being dropped.
/// </summary>
public interface IGroundedActionExecutor
{
    Task<ActionReceipt> ExecuteAsync(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct);
}

/// <summary>
/// Optional executor capability: the orchestrator supplies the captured
/// window's physical-pixel rectangle so canvas-relative click/drag
/// coordinates resolve against the real target window instead of a hardcoded
/// 1920x1080 desktop.
/// </summary>
public interface ICanvasAwareActionExecutor
{
    Task<ActionReceipt> ExecuteAsync(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding,
        CanvasRect? canvasRect,
        CancellationToken ct);
}

/// <summary>
/// Optional executor capability: callers can disable the UIA invocation path
/// for a specific action (for example browser pages) while leaving UIA
/// grounding/reading untouched and keeping the rest of the mechanism ladder.
/// </summary>
public interface IUiaControlledActionExecutor
{
    Task<ActionReceipt> ExecuteAsync(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding,
        CanvasRect? canvasRect,
        bool allowUia,
        CancellationToken ct);
}

/// <summary>
/// Hybrid, direct-first action executor. Every intent goes through the
/// <see cref="SafeCatalog"/> and the <see cref="MechanismResolver"/> ladder;
/// blocked/unknown intents fail closed with a failed receipt and never invoke
/// anything. The mechanism used is recorded in the receipt message as
/// <c>Mechanism=&lt;name&gt;</c>.
/// </summary>
public class ActionExecutor : IActionExecutor, IGroundedActionExecutor, ICanvasAwareActionExecutor, IUiaControlledActionExecutor
{
    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge",
        "chrome",
        "brave",
        "firefox",
        "opera",
        "vivaldi",
        "arc"
    };

    private readonly SafeCatalog _catalog;
    private readonly MechanismResolver _resolver;
    private readonly IElementLookup _elementLookup;
    private readonly Func<CanvasRect, MechanismResolver>? _resolverFactory;

    /// <summary>
    /// True for the Chromium/Gecko browser process names whose pages must not
    /// be clicked through UIA Invoke (it is unreliable for web content).
    /// </summary>
    public static bool IsBrowserProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var normalized = processName.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }

        return BrowserProcessNames.Contains(normalized);
    }

    public ActionExecutor(
        IProcessLauncher processLauncher,
        Action<int, int, string>? onPointerAction = null,
        IUiaProbe? uiaProbe = null,
        IUiaBridge? uiaBridge = null)
        : this(CreateDefaultResolver(
            processLauncher ?? throw new ArgumentNullException(nameof(processLauncher)),
            onPointerAction: onPointerAction,
            uiaProbe: uiaProbe,
            uiaBridge: uiaBridge))
    {
        var launcher = processLauncher;
        _resolverFactory = canvasRect =>
            CreateDefaultResolver(
                launcher,
                canvasRect,
                onPointerAction,
                uiaProbe,
                uiaBridge);
    }

    public ActionExecutor(
        MechanismResolver resolver,
        SafeCatalog? catalog = null,
        IElementLookup? elementLookup = null,
        Func<CanvasRect, MechanismResolver>? resolverFactory = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _catalog = catalog ?? new SafeCatalog();
        _elementLookup = elementLookup ?? new NullElementLookup();
        _resolverFactory = resolverFactory;
    }

    public Task<ActionReceipt> ExecuteAsync(ActionIntent intent)
    {
        return ExecuteAsync(intent, CancellationToken.None);
    }

    public async Task<ActionReceipt> ExecuteAsync(ActionIntent intent, CancellationToken ct)
    {
        return await ExecuteAsync(intent, null, ct).ConfigureAwait(false);
    }

    public Task<ActionReceipt> ExecuteAsync(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct)
    {
        return ExecuteAsync(intent, grounding, canvasRect: null, ct);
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
        var resolver = _resolver;
        if (canvasRect is { Width: > 0, Height: > 0 } rect &&
            double.IsFinite(rect.Left) &&
            double.IsFinite(rect.Top) &&
            double.IsFinite(rect.Width) &&
            double.IsFinite(rect.Height) &&
            _resolverFactory is not null)
        {
            resolver = _resolverFactory(rect);
        }

        return ExecuteCoreAsync(intent, grounding, resolver, allowUia, ct);
    }

    private async Task<ActionReceipt> ExecuteCoreAsync(
        ActionIntent intent,
        IReadOnlyList<UIElement>? grounding,
        MechanismResolver resolver,
        bool allowUia,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(intent);

        var stopwatch = Stopwatch.StartNew();

        if (!_catalog.TryResolve(intent, out var command))
        {
            stopwatch.Stop();
            return Failed(
                mechanism: null,
                $"Blocked: unknown or unsafe intent '{intent.ActionType}'.",
                stopwatch);
        }

        Mechanism? mechanism = null;
        try
        {
            var target = PreferEditableTarget(
                command,
                ResolveTarget(command, grounding),
                grounding);
            if (target is null &&
                !string.IsNullOrWhiteSpace(command.ElementId) &&
                !command.HasCanvasCoords)
            {
                stopwatch.Stop();
                return Failed(
                    mechanism: null,
                    $"Blocked: could not resolve target '{command.ElementId}' to a UI element.",
                    stopwatch);
            }

            var decision = resolver.Resolve(command, target, allowUia);
            mechanism = decision.Mechanism;

            var result = await decision.Invoker
                .InvokeAsync(command, target, ct)
                .ConfigureAwait(false);

            // A UIA/Win32-message invoke is best-effort. When the targeted
            // pattern fails or throws off the UI thread, fall back to
            // synthesized input and record the mechanism that actually ran.
            if (!result.Success &&
                mechanism is Mechanism.Uia or Mechanism.Win32Message &&
                resolver.TryGetInvoker(Mechanism.SynthesizedInput, out var fallback))
            {
                mechanism = Mechanism.SynthesizedInput;
                result = await fallback
                    .InvokeAsync(command, target, ct)
                    .ConfigureAwait(false);
            }

            stopwatch.Stop();
            return new ActionReceipt
            {
                Status = result.Success ? ActionStatus.Success : ActionStatus.Failed,
                Message = FormatMessage(mechanism, result.Detail),
                ElapsedMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return Failed(mechanism, $"Execution error: {ex.Message}", stopwatch);
        }
    }

    /// <summary>
    /// Resolves an intent target against the grounding map. Order: exact id,
    /// case-insensitive id, exact name, contained name, then a unique raw
    /// control type. Returns null rather than guessing when ambiguous.
    /// </summary>
    private UIElement? ResolveTarget(SafeCommand command, IReadOnlyList<UIElement>? grounding)
    {
        if (string.IsNullOrWhiteSpace(command.ElementId))
        {
            return null;
        }

        var key = command.ElementId.Trim();

        var byId = _elementLookup.Find(key);
        if (byId is not null)
        {
            return byId;
        }

        if (grounding is null || grounding.Count == 0)
        {
            return null;
        }

        var valid = grounding.Where(element => element is not null).ToList();

        var exactId = valid.FirstOrDefault(element =>
            string.Equals(element.Id, key, StringComparison.Ordinal)) ??
            valid.FirstOrDefault(element =>
                string.Equals(element.Id, key, StringComparison.OrdinalIgnoreCase));
        if (exactId is not null)
        {
            return exactId;
        }

        var exactName = valid.FirstOrDefault(element =>
            string.Equals(element.Name, key, StringComparison.OrdinalIgnoreCase));
        if (exactName is not null)
        {
            return exactName;
        }

        var contained = valid
            .Where(element =>
                !string.IsNullOrWhiteSpace(element.Name) &&
                (element.Name.Contains(key, StringComparison.OrdinalIgnoreCase) ||
                 key.Contains(element.Name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (contained.Count == 1)
        {
            return contained[0];
        }

        var controlType = key.StartsWith("ControlType.", StringComparison.OrdinalIgnoreCase)
            ? key["ControlType.".Length..]
            : key;
        var byType = valid
            .Where(element =>
                element.ControlType.Contains(controlType, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return byType.Count == 1 ? byType[0] : null;
    }

    /// <summary>
    /// For type actions the destination must be an editable element. If the
    /// model's target is missing or not editable but exactly one editable
    /// element exists in the grounding map, use it instead of pasting blindly.
    /// </summary>
    private static UIElement? PreferEditableTarget(
        SafeCommand command,
        UIElement? resolved,
        IReadOnlyList<UIElement>? grounding)
    {
        if (command.Kind != SafeCommandKind.UiType ||
            grounding is null ||
            grounding.Count == 0 ||
            IsEditable(resolved))
        {
            return resolved;
        }

        var editable = grounding
            .Where(element => element is not null && IsEditable(element))
            .ToList();
        return editable.Count == 1 ? editable[0] : resolved;
    }

    private static bool IsEditable(UIElement? element)
    {
        if (element is null)
        {
            return false;
        }

        return element.ControlType.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
               element.ControlType.Contains("Document", StringComparison.OrdinalIgnoreCase) ||
               element.ControlType.Contains("TextInput", StringComparison.OrdinalIgnoreCase);
    }

    private static ActionReceipt Failed(
        Mechanism? mechanism,
        string detail,
        Stopwatch stopwatch)
    {
        return new ActionReceipt
        {
            Status = ActionStatus.Failed,
            Message = FormatMessage(mechanism, detail),
            ElapsedMs = (int)stopwatch.ElapsedMilliseconds
        };
    }

    private static string FormatMessage(Mechanism? mechanism, string detail)
    {
        var tag = mechanism is null ? "Mechanism=None" : $"Mechanism={mechanism}";
        return string.IsNullOrWhiteSpace(detail) ? tag : $"{tag}; {detail}";
    }

    private static MechanismResolver CreateDefaultResolver(
        IProcessLauncher processLauncher,
        CanvasRect? canvasRect = null,
        Action<int, int, string>? onPointerAction = null,
        IUiaProbe? uiaProbe = null,
        IUiaBridge? uiaBridge = null)
    {
        var input = new Win32InputSimulator
        {
            OnPointerAction = onPointerAction
        };

        // Captured frame bounds are physical pixels, so the DPI scale is 1.0.
        var canvas = canvasRect ?? new CanvasRect(0, 0, 1920, 1080);
        var invokers = new IMechanismInvoker[]
        {
            new ApiOrComInvoker(new SystemApiBridge()),
            new VettedLaunchInvoker(processLauncher),
            new SystemPowerInvoker(new DefaultSystemPowerExecutor(processLauncher)),
            new UiaInvoker(uiaBridge ?? new NoopUiaBridge()),
            new Win32MessageInvoker(new NoopWin32MessageSender()),
            new SynthesizedInputInvoker(input, dpiScale: 1.0, canvasRect: canvas),
            new VisionCoordsInvoker(input, canvas, dpiScale: 1.0)
        };

        return new MechanismResolver(
            uiaProbe ?? new NoUiaProbe(),
            new ExecutionCapabilities(),
            invokers);
    }
}
