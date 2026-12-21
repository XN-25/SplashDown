using System.Diagnostics;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Automation;

/// <summary>
/// Hybrid, direct-first action executor. Every intent goes through the
/// <see cref="SafeCatalog"/> and the <see cref="MechanismResolver"/> ladder;
/// blocked/unknown intents fail closed with a failed receipt and never invoke
/// anything. The mechanism used is recorded in the receipt message as
/// <c>Mechanism=&lt;name&gt;</c>.
/// </summary>
public class ActionExecutor : IActionExecutor
{
    private readonly SafeCatalog _catalog;
    private readonly MechanismResolver _resolver;
    private readonly IElementLookup _elementLookup;

    public ActionExecutor(IProcessLauncher processLauncher)
        : this(CreateDefaultResolver(
            processLauncher ?? throw new ArgumentNullException(nameof(processLauncher))))
    {
    }

    public ActionExecutor(
        MechanismResolver resolver,
        SafeCatalog? catalog = null,
        IElementLookup? elementLookup = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _catalog = catalog ?? new SafeCatalog();
        _elementLookup = elementLookup ?? new NullElementLookup();
    }

    public Task<ActionReceipt> ExecuteAsync(ActionIntent intent)
    {
        return ExecuteAsync(intent, CancellationToken.None);
    }

    public async Task<ActionReceipt> ExecuteAsync(ActionIntent intent, CancellationToken ct)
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
            var target = ResolveTarget(command);
            var decision = _resolver.Resolve(command, target);
            mechanism = decision.Mechanism;

            var result = await decision.Invoker
                .InvokeAsync(command, target, ct)
                .ConfigureAwait(false);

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

    private UIElement? ResolveTarget(SafeCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.ElementId))
        {
            return null;
        }

        return _elementLookup.Find(command.ElementId);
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

    private static MechanismResolver CreateDefaultResolver(IProcessLauncher processLauncher)
    {
        var input = new Win32InputSimulator();
        var invokers = new IMechanismInvoker[]
        {
            new ApiOrComInvoker(new SystemApiBridge()),
            new VettedLaunchInvoker(processLauncher),
            new UiaInvoker(new NoopUiaBridge()),
            new Win32MessageInvoker(new NoopWin32MessageSender()),
            new SynthesizedInputInvoker(input),
            new VisionCoordsInvoker(input, new CanvasRect(0, 0, 1920, 1080))
        };

        return new MechanismResolver(
            new NoUiaProbe(),
            new ExecutionCapabilities(),
            invokers);
    }
}
