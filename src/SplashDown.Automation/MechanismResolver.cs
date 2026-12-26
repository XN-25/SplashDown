using SplashDown.Core.Models;

namespace SplashDown.Automation;

public enum Mechanism
{
    ApiOrCom,
    VettedLaunch,
    Uia,
    Win32Message,
    SynthesizedInput,
    VisionCoords,
    SystemPower
}

/// <summary>
/// What the host currently offers. Defaults are deliberately conservative:
/// no API/COM bridge and no Win32 message sender until one is injected.
/// </summary>
public sealed record ExecutionCapabilities(
    bool ApiOrComAvailable = false,
    bool VettedLaunchAvailable = true,
    bool Win32MessageAvailable = false,
    bool SynthesizedInputAvailable = true,
    bool VisionCoordsAvailable = true);

/// <summary>Injectable UIA availability probe (faked in tests).</summary>
public interface IUiaProbe
{
    bool IsUiaAvailable(UIElement? target);
}

public sealed class NoUiaProbe : IUiaProbe
{
    public bool IsUiaAvailable(UIElement? target) => false;
}

public sealed record InvocationResult(bool Success, string Detail);

public interface IMechanismInvoker
{
    Mechanism Mechanism { get; }

    Task<InvocationResult> InvokeAsync(SafeCommand command, UIElement? target, CancellationToken ct);
}

public sealed record MechanismDecision(Mechanism Mechanism, IMechanismInvoker Invoker);

/// <summary>
/// Direct-first mechanism ladder:
/// ApiOrCom &gt; VettedLaunch &gt; Uia &gt; Win32Message &gt; SynthesizedInput &gt; VisionCoords.
/// Vision coordinates are only ever selected when no UIElement is available.
/// </summary>
public sealed class MechanismResolver
{
    private readonly IUiaProbe _uiaProbe;
    private readonly ExecutionCapabilities _capabilities;
    private readonly IReadOnlyDictionary<Mechanism, IMechanismInvoker> _invokers;

    public MechanismResolver(
        IUiaProbe uiaProbe,
        ExecutionCapabilities? capabilities,
        IEnumerable<IMechanismInvoker> invokers)
    {
        _uiaProbe = uiaProbe ?? throw new ArgumentNullException(nameof(uiaProbe));
        _capabilities = capabilities ?? new ExecutionCapabilities();
        ArgumentNullException.ThrowIfNull(invokers);

        var map = new Dictionary<Mechanism, IMechanismInvoker>();
        foreach (var invoker in invokers)
        {
            if (invoker is null)
            {
                throw new ArgumentException("Invokers must not be null.", nameof(invokers));
            }

            map[invoker.Mechanism] = invoker;
        }

        _invokers = map;
    }

    public ExecutionCapabilities Capabilities => _capabilities;

    public bool TryGetInvoker(Mechanism mechanism, out IMechanismInvoker invoker)
    {
        return _invokers.TryGetValue(mechanism, out invoker!);
    }

    public MechanismDecision Resolve(SafeCommand command, UIElement? target, bool allowUia = true)
    {
        ArgumentNullException.ThrowIfNull(command);

        var mechanism = SelectMechanism(command, target, allowUia);
        if (!_invokers.TryGetValue(mechanism, out var invoker))
        {
            throw new InvalidOperationException($"No invoker registered for mechanism '{mechanism}'.");
        }

        return new MechanismDecision(mechanism, invoker);
    }

    public Mechanism SelectMechanism(SafeCommand command, UIElement? target, bool allowUia = true)
    {
        ArgumentNullException.ThrowIfNull(command);

        // 0. Vetted Windows power actions always use the dedicated invoker.
        if (command.Kind == SafeCommandKind.SystemPower)
        {
            return Mechanism.SystemPower;
        }

        // 1. Direct API / COM path.
        if (_capabilities.ApiOrComAvailable)
        {
            return Mechanism.ApiOrCom;
        }

        // 2. Vetted parameterized launch or fixed URL template.
        if (IsDirectLaunch(command.Kind) && _capabilities.VettedLaunchAvailable)
        {
            return Mechanism.VettedLaunch;
        }

        // 3-5. Element-targeted interaction.
        if (target is not null)
        {
            if (allowUia && SupportsUia(command) && _uiaProbe.IsUiaAvailable(target))
            {
                return Mechanism.Uia;
            }

            if (_capabilities.Win32MessageAvailable && SupportsWin32Message(command))
            {
                return Mechanism.Win32Message;
            }

            // Synthesized input (SendInput / clipboard). Vision coordinates are
            // never used when an element is available.
            return Mechanism.SynthesizedInput;
        }

        // 6. Vision coordinates only when no element exists and the command is
        // coordinate-based (3D/WebGL canvases).
        if ((command.Kind is SafeCommandKind.UiClick
                or SafeCommandKind.Drag
                or SafeCommandKind.Hover) &&
            _capabilities.VisionCoordsAvailable)
        {
            return Mechanism.VisionCoords;
        }

        if (_capabilities.SynthesizedInputAvailable)
        {
            return Mechanism.SynthesizedInput;
        }

        return Mechanism.SynthesizedInput;
    }

    private static bool IsDirectLaunch(SafeCommandKind kind)
    {
        return kind is SafeCommandKind.LaunchApp
            or SafeCommandKind.OpenUrl
            or SafeCommandKind.WebSearch
            or SafeCommandKind.OpenFile;
    }

    /// <summary>
    /// UIA invokes only single clicks on real clickable patterns; text entry
    /// (clipboard paste), double-clicks and non-click commands stay on
    /// synthesized input.
    /// </summary>
    private static bool SupportsUia(SafeCommand command)
    {
        return command.Kind == SafeCommandKind.UiClick && command.ClickCount <= 1;
    }

    private static bool SupportsWin32Message(SafeCommand command)
    {
        if (command.Kind == SafeCommandKind.UiClick && command.ClickCount > 1)
        {
            return false;
        }

        return command.Kind is SafeCommandKind.UiClick
            or SafeCommandKind.UiType
            or SafeCommandKind.Scroll;
    }
}
