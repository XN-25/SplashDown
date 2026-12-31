using System.Drawing;
using System.Runtime.InteropServices;
using SplashDown.Core.Models;

namespace SplashDown.Automation;

public interface IElementLookup
{
    UIElement? Find(string elementId);
}

/// <summary>
/// Optional input capability: bring the target element's window to the
/// foreground before synthesized input. API/COM/UIA paths do not use it.
/// </summary>
public interface ITargetFocuser
{
    void FocusTarget(UIElement? target);
}

public sealed class NullElementLookup : IElementLookup
{
    public UIElement? Find(string elementId) => null;
}

/// <summary>Direct API/COM bridge. Implementations must never shell out.</summary>
public interface IApiBridge
{
    Task<bool> ExecuteAsync(SafeCommand command, CancellationToken ct);
}

/// <summary>UIA bridge. Injectable so tests can fake availability/invocation.</summary>
public interface IUiaBridge
{
    Task<bool> InvokeAsync(SafeCommand command, UIElement target, CancellationToken ct);
}

/// <summary>Win32 window-message bridge (WM_*). Injectable.</summary>
public interface IWin32MessageSender
{
    Task<bool> SendAsync(SafeCommand command, UIElement target, CancellationToken ct);
}

public sealed class NoopUiaBridge : IUiaBridge
{
    public Task<bool> InvokeAsync(SafeCommand command, UIElement target, CancellationToken ct)
    {
        return Task.FromResult(false);
    }
}

public sealed class NoopWin32MessageSender : IWin32MessageSender
{
    public Task<bool> SendAsync(SafeCommand command, UIElement target, CancellationToken ct)
    {
        return Task.FromResult(false);
    }
}

/// <summary>
/// Managed System.IO bridge for the vetted FileOp command. This is the direct
/// API path for file operations; no command text is ever constructed.
/// </summary>
public sealed class SystemApiBridge : IApiBridge
{
    public Task<bool> ExecuteAsync(SafeCommand command, CancellationToken ct)
    {
        if (command.Kind != SafeCommandKind.FileOp)
        {
            return Task.FromResult(false);
        }

        try
        {
            switch (command.FileOperation)
            {
                case "delete":
                    if (!File.Exists(command.FilePath))
                    {
                        return Task.FromResult(false);
                    }

                    File.Delete(command.FilePath);
                    return Task.FromResult(true);

                case "mkdir":
                    Directory.CreateDirectory(command.FilePath);
                    return Task.FromResult(true);

                case "copy":
                    File.Copy(command.FilePath, command.Destination, overwrite: false);
                    return Task.FromResult(true);

                case "move":
                case "rename":
                    File.Move(command.FilePath, command.Destination, overwrite: false);
                    return Task.FromResult(true);

                default:
                    return Task.FromResult(false);
            }
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            return Task.FromResult(false);
        }
    }
}

public sealed class ApiOrComInvoker : IMechanismInvoker
{
    private readonly IApiBridge _bridge;

    public ApiOrComInvoker(IApiBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
    }

    public Mechanism Mechanism => Mechanism.ApiOrCom;

    public async Task<InvocationResult> InvokeAsync(
        SafeCommand command,
        UIElement? target,
        CancellationToken ct)
    {
        var success = await _bridge.ExecuteAsync(command, ct).ConfigureAwait(false);
        return success
            ? new InvocationResult(true, $"Executed {command.Kind} via API/COM.")
            : new InvocationResult(false, $"API/COM bridge could not execute {command.Kind}.");
    }
}

public sealed class VettedLaunchInvoker : IMechanismInvoker
{
    private const string SearchUrlTemplate = "https://www.google.com/search?q=";

    private readonly IProcessLauncher _launcher;

    public VettedLaunchInvoker(IProcessLauncher launcher)
    {
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    }

    public Mechanism Mechanism => Mechanism.VettedLaunch;

    public async Task<InvocationResult> InvokeAsync(
        SafeCommand command,
        UIElement? target,
        CancellationToken ct)
    {
        switch (command.Kind)
        {
            case SafeCommandKind.LaunchApp:
            {
                var launched = await _launcher.LaunchAsync(command.App, command.Args).ConfigureAwait(false);
                return launched
                    ? new InvocationResult(true, $"Launched {command.App}.")
                    : new InvocationResult(false, $"Failed to launch {command.App}.");
            }

            case SafeCommandKind.OpenUrl:
            {
                var opened = await _launcher.LaunchAsync(command.Url).ConfigureAwait(false);
                return opened
                    ? new InvocationResult(true, $"Opened {command.Url}.")
                    : new InvocationResult(false, $"Failed to open {command.Url}.");
            }

            case SafeCommandKind.WebSearch:
            {
                // Fixed template + URL-escaped validated query.
                var url = SearchUrlTemplate + Uri.EscapeDataString(command.Query);
                var opened = await _launcher.LaunchAsync(url).ConfigureAwait(false);
                return opened
                    ? new InvocationResult(true, $"Searched for '{command.Query}'.")
                    : new InvocationResult(false, $"Failed to search for '{command.Query}'.");
            }

            case SafeCommandKind.OpenFile:
            {
                var opened = await _launcher.OpenFileAsync(command.FilePath).ConfigureAwait(false);
                return opened
                    ? new InvocationResult(true, $"Opened {command.FilePath}.")
                    : new InvocationResult(false, $"Failed to open {command.FilePath}.");
            }

            default:
                return new InvocationResult(
                    false,
                    $"Vetted launch cannot execute '{command.Kind}'.");
        }
    }
}

/// <summary>
/// Mockable Windows power executor. Implementations must never build raw shell
/// command strings; the default uses Win32 APIs for lock/sleep and fixed
/// argument arrays for shutdown.exe.
/// </summary>
public interface ISystemPowerExecutor
{
    Task<bool> ExecuteAsync(string action, CancellationToken ct);
}

public sealed class DefaultSystemPowerExecutor : ISystemPowerExecutor
{
    private readonly IProcessLauncher _launcher;
    private readonly Func<bool> _lockWorkstation;
    private readonly Func<bool> _suspend;

    public DefaultSystemPowerExecutor(
        IProcessLauncher launcher,
        Func<bool>? lockWorkstation = null,
        Func<bool>? suspend = null)
    {
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _lockWorkstation = lockWorkstation ?? (() => LockWorkStation());
        _suspend = suspend ?? (() => SetSuspendState(false, false, false));
    }

    public Task<bool> ExecuteAsync(string action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return action?.Trim().ToLowerInvariant() switch
        {
            "lock" => Task.FromResult(_lockWorkstation()),
            "sleep" => Task.FromResult(_suspend()),
            "restart" => _launcher.LaunchAsync("shutdown.exe", new[] { "/r", "/t", "5" }),
            "shutdown" => _launcher.LaunchAsync("shutdown.exe", new[] { "/s", "/t", "5" }),
            _ => Task.FromResult(false)
        };
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(
        bool hibernate,
        bool forceCritical,
        bool disableWakeEvent);
}

public sealed class SystemPowerInvoker : IMechanismInvoker
{
    private readonly ISystemPowerExecutor _executor;

    public SystemPowerInvoker(ISystemPowerExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public Mechanism Mechanism => Mechanism.SystemPower;

    public async Task<InvocationResult> InvokeAsync(
        SafeCommand command,
        UIElement? target,
        CancellationToken ct)
    {
        if (command.Kind != SafeCommandKind.SystemPower)
        {
            return new InvocationResult(
                false,
                $"System power cannot execute '{command.Kind}'.");
        }

        var action = command.SystemPowerAction?.Trim().ToLowerInvariant() ?? string.Empty;
        if (action is not ("lock" or "sleep" or "restart" or "shutdown"))
        {
            return new InvocationResult(
                false,
                $"Unsupported system power action '{action}'.");
        }

        var success = await _executor.ExecuteAsync(action, ct).ConfigureAwait(false);
        return success
            ? new InvocationResult(true, $"Executed Windows {action}.")
            : new InvocationResult(false, $"Failed to execute Windows {action}.");
    }
}

public sealed class UiaInvoker : IMechanismInvoker
{
    private readonly IUiaBridge _bridge;

    public UiaInvoker(IUiaBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
    }

    public Mechanism Mechanism => Mechanism.Uia;

    public async Task<InvocationResult> InvokeAsync(
        SafeCommand command,
        UIElement? target,
        CancellationToken ct)
    {
        if (target is null)
        {
            return new InvocationResult(false, "UIA requires a target element.");
        }

        var success = await _bridge.InvokeAsync(command, target, ct).ConfigureAwait(false);
        return success
            ? new InvocationResult(true, $"Invoked {command.Kind} on '{target.Id}' via UIA.")
            : new InvocationResult(false, $"UIA failed for '{target.Id}'.");
    }
}

public sealed class Win32MessageInvoker : IMechanismInvoker
{
    private readonly IWin32MessageSender _sender;

    public Win32MessageInvoker(IWin32MessageSender sender)
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
    }

    public Mechanism Mechanism => Mechanism.Win32Message;

    public async Task<InvocationResult> InvokeAsync(
        SafeCommand command,
        UIElement? target,
        CancellationToken ct)
    {
        if (target is null)
        {
            return new InvocationResult(false, "Win32 messages require a target element.");
        }

        var success = await _sender.SendAsync(command, target, ct).ConfigureAwait(false);
        return success
            ? new InvocationResult(true, $"Sent Win32 message for {command.Kind} to '{target.Id}'.")
            : new InvocationResult(false, $"Win32 message failed for '{target.Id}'.");
    }
}

/// <summary>
/// Synthesized input invoker: uses element bounds (DPI-scaled) when a target
/// exists, otherwise canvas-relative coordinates. Text goes through clipboard
/// paste and key combos through the simulator.
/// </summary>
public sealed class SynthesizedInputInvoker : IMechanismInvoker
{
    private const int WheelDeltaStep = 120;

    private readonly IInputSimulator _input;
    private readonly double _dpiScale;
    private readonly CanvasRect? _canvasRect;

    public SynthesizedInputInvoker(
        IInputSimulator input,
        double dpiScale = 1.0,
        CanvasRect? canvasRect = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        DpiScaling.ValidateScale(dpiScale);
        _dpiScale = dpiScale;
        _canvasRect = canvasRect;
    }

    public Mechanism Mechanism => Mechanism.SynthesizedInput;

    public Task<InvocationResult> InvokeAsync(
        SafeCommand command,
        UIElement? target,
        CancellationToken ct)
    {
        try
        {
            switch (command.Kind)
            {
                case SafeCommandKind.UiClick:
                {
                    if (!TryResolvePoint(command, target, out var point))
                    {
                        return Task.FromResult(new InvocationResult(
                            false,
                            "No element bounds or canvas coordinates available for click."));
                    }

                    FocusTarget(target);
                    ClickWithCount(point, command.ClickCount);
                    return Task.FromResult(new InvocationResult(
                        true,
                        command.ClickCount == 2
                            ? $"Double-clicked at {point.X},{point.Y} via synthesized input."
                            : $"Clicked at {point.X},{point.Y} via synthesized input."));
                }

                case SafeCommandKind.Hover:
                {
                    if (!TryResolvePoint(command, target, out var point))
                    {
                        return Task.FromResult(new InvocationResult(
                            false,
                            "No element bounds or canvas coordinates available for hover."));
                    }

                    FocusTarget(target);
                    _input.Hover(point);
                    // Allow CSS/Teams/YouTube hover menus to appear before the
                    // next screenshot is captured.
                    Thread.Sleep(180);
                    return Task.FromResult(new InvocationResult(
                        true,
                        $"Hovered at {point.X},{point.Y} via synthesized input."));
                }

                case SafeCommandKind.UiType:
                case SafeCommandKind.DocInsert:
                {
                    FocusTarget(target);
                    // type_at_coords is atomic: when explicit canvas
                    // coordinates are present, click that exact point instead
                    // of guessing from element bounds.
                    if (!TryClickCanvasPoint(command))
                    {
                        TryClickTarget(target);
                    }

                    // Let a newly focused editor (e.g. minimized Word restored
                    // to the foreground) latch focus before Ctrl+V fires, so
                    // paste lands in the intended app rather than the previous
                    // window.
                    Thread.Sleep(50);

                    if (command.ReplaceExisting)
                    {
                        // Search/address bars: select the existing query so the
                        // paste replaces it instead of appending to it. Off by
                        // default so document content is never wiped.
                        _input.KeyCombo(["ctrl", "a"]);
                        Thread.Sleep(40);
                    }

                    var normalizedControlType = target?.ControlType ?? string.Empty;
                    const string ctrlPrefix = "ControlType.";
                    if (normalizedControlType.StartsWith(ctrlPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        normalizedControlType = normalizedControlType[ctrlPrefix.Length..];
                    }
                    var isComboBox = normalizedControlType.Equals(
                        "ComboBox", StringComparison.OrdinalIgnoreCase);

                    if (isComboBox && !command.ReplaceExisting)
                    {
                        // HTML <select> / native ComboBox ignores Ctrl+V paste
                        // in Chromium/Edge; character keystrokes trigger native
                        // typeahead option selection instead.
                        _input.SendKeys(command.Text);
                        return Task.FromResult(new InvocationResult(
                            true,
                            $"Inserted text ({command.Text.Length} chars) via SendKeys typeahead."));
                    }

                    _input.Paste(command.Text);
                    return Task.FromResult(new InvocationResult(
                        true,
                        $"Inserted text ({command.Text.Length} chars) via clipboard paste."));
                }

                case SafeCommandKind.Scroll:
                {
                    FocusTarget(target);
                    var direction = command.Direction.ToLowerInvariant();
                    var sign = direction is "up" or "left" ? 1 : -1;
                    Point? at = null;
                    if (command.HasCanvasCoords && _canvasRect is not null)
                    {
                        at = _canvasRect.Value.MapNormalized(command.X, command.Y, _dpiScale);
                    }
                    else if (target?.BoundingBox is { } box &&
                             double.IsFinite(box.X) &&
                             double.IsFinite(box.Y) &&
                             double.IsFinite(box.Width) &&
                             double.IsFinite(box.Height))
                    {
                        var logical = new Point(
                            (int)Math.Round(box.X + (box.Width / 2.0)),
                            (int)Math.Round(box.Y + (box.Height / 2.0)));
                        at = DpiScaling.ToPhysical(logical, _dpiScale);
                    }

                    _input.Wheel(sign * command.Amount * WheelDeltaStep, at);
                    return Task.FromResult(new InvocationResult(
                        true,
                        at is { } point
                            ? $"Scrolled {direction} by {command.Amount} at {point.X},{point.Y}."
                            : $"Scrolled {direction} by {command.Amount}."));
                }

                case SafeCommandKind.Drag:
                {
                    if (_canvasRect is null)
                    {
                        return Task.FromResult(new InvocationResult(
                            false,
                            "Synthesized drag requires a target canvas."));
                    }

                    var from = _canvasRect.Value.MapNormalized(command.FromX, command.FromY, _dpiScale);
                    var to = _canvasRect.Value.MapNormalized(command.ToX, command.ToY, _dpiScale);
                    _input.Drag(from, to, command.Steps);
                    return Task.FromResult(new InvocationResult(
                        true,
                        $"Dragged from {from.X},{from.Y} to {to.X},{to.Y}."));
                }

                case SafeCommandKind.KeyCombo:
                {
                    _input.KeyCombo(command.Keys.ToArray());
                    return Task.FromResult(new InvocationResult(
                        true,
                        $"Sent key combo {string.Join('+', command.Keys)}."));
                }

                default:
                    return Task.FromResult(new InvocationResult(
                        false,
                        $"Synthesized input cannot execute '{command.Kind}'."));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(new InvocationResult(false, ex.Message));
        }
    }

    private void FocusTarget(UIElement? target)
    {
        if (target is not null && _input is ITargetFocuser focuser)
        {
            focuser.FocusTarget(target);
        }
    }

    private void ClickWithCount(Point point, int clickCount)
    {
        _input.Click(point);
        if (clickCount > 1)
        {
            // Crisp double-click interval; both clicks target the same point.
            Thread.Sleep(40);
            _input.Click(point);
        }
    }

    /// <summary>
    /// Clicks the explicit canvas point for coordinate-based commands. Returns
    /// false when the command carries no coordinates or no canvas is known so
    /// the caller can fall back to element bounds.
    /// </summary>
    private bool TryClickCanvasPoint(SafeCommand command)
    {
        if (!command.HasCanvasCoords || _canvasRect is not { } canvas)
        {
            return false;
        }

        var point = canvas.MapNormalized(command.X, command.Y, _dpiScale);
        _input.Click(point);
        Thread.Sleep(150);
        return true;
    }

    /// <summary>
    /// Places the caret in the target before typing. Focusing the window is not
    /// enough: the text control itself must receive a click. Only editable or
    /// text-bearing controls are auto-clicked; panes, windows and groups would
    /// move focus to a container instead of a caret.
    /// </summary>
    private void TryClickTarget(UIElement? target)
    {
        if (!IsEditableControlType(target?.ControlType) ||
            target?.BoundingBox is not { } box ||
            !double.IsFinite(box.X) ||
            !double.IsFinite(box.Y) ||
            !double.IsFinite(box.Width) ||
            !double.IsFinite(box.Height))
        {
            return;
        }

        var logical = new Point(
            (int)Math.Round(box.X + (box.Width / 2.0)),
            (int)Math.Round(box.Y + (box.Height / 2.0)));
        _input.Click(DpiScaling.ToPhysical(logical, _dpiScale));
        Thread.Sleep(150);
    }

    private static bool IsEditableControlType(string? controlType)
    {
        if (string.IsNullOrWhiteSpace(controlType))
        {
            return false;
        }

        var normalized = controlType.Trim();
        const string prefix = "ControlType.";
        if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[prefix.Length..];
        }

        return normalized.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("Document", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("TextBox", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("RichEdit", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("ComboBox", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryResolvePoint(SafeCommand command, UIElement? target, out Point point)
    {
        // Explicit canvas coordinates (click_element with x/y, or
        // type_at_coords) win over an element bounding box.
        if (command.HasCanvasCoords && _canvasRect is not null)
        {
            point = _canvasRect.Value.MapNormalized(command.X, command.Y, _dpiScale);
            return true;
        }

        if (target?.BoundingBox is not null)
        {
            var logical = new Point(
                (int)Math.Round(target.BoundingBox.X + (target.BoundingBox.Width / 2.0)),
                (int)Math.Round(target.BoundingBox.Y + (target.BoundingBox.Height / 2.0)));
            point = DpiScaling.ToPhysical(logical, _dpiScale);
            return true;
        }

        point = default;
        return false;
    }
}

/// <summary>
/// Last-resort vision-coordinate invoker. Only valid when no element was
/// resolved; maps normalized canvas coordinates (0..1) to physical pixels.
/// </summary>
public sealed class VisionCoordsInvoker : IMechanismInvoker
{
    private readonly IInputSimulator _input;
    private readonly CanvasRect _canvasRect;
    private readonly double _dpiScale;

    public VisionCoordsInvoker(IInputSimulator input, CanvasRect canvasRect, double dpiScale = 1.0)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        DpiScaling.ValidateScale(dpiScale);
        _canvasRect = canvasRect;
        _dpiScale = dpiScale;
    }

    public Mechanism Mechanism => Mechanism.VisionCoords;

    public Task<InvocationResult> InvokeAsync(
        SafeCommand command,
        UIElement? target,
        CancellationToken ct)
    {
        if (target is not null)
        {
            return Task.FromResult(new InvocationResult(
                false,
                "Vision coordinates are not used when an element is available."));
        }

        try
        {
            switch (command.Kind)
            {
                case SafeCommandKind.UiClick when command.HasCanvasCoords:
                {
                    var point = _canvasRect.MapNormalized(command.X, command.Y, _dpiScale);
                    _input.Click(point);
                    if (command.ClickCount == 2)
                    {
                        Thread.Sleep(40);
                        _input.Click(point);
                    }

                    return Task.FromResult(new InvocationResult(
                        true,
                        command.ClickCount == 2
                            ? $"Double-clicked canvas point at {point.X},{point.Y}."
                            : $"Clicked canvas point at {point.X},{point.Y}."));
                }

                case SafeCommandKind.Hover when command.HasCanvasCoords:
                {
                    var point = _canvasRect.MapNormalized(command.X, command.Y, _dpiScale);
                    _input.Hover(point);
                    Thread.Sleep(180);
                    return Task.FromResult(new InvocationResult(
                        true,
                        $"Hovered canvas point at {point.X},{point.Y}."));
                }

                case SafeCommandKind.Drag:
                {
                    var from = _canvasRect.MapNormalized(command.FromX, command.FromY, _dpiScale);
                    var to = _canvasRect.MapNormalized(command.ToX, command.ToY, _dpiScale);
                    _input.Drag(from, to, command.Steps);
                    return Task.FromResult(new InvocationResult(
                        true,
                        $"Dragged canvas points {from.X},{from.Y} to {to.X},{to.Y}."));
                }

                default:
                    return Task.FromResult(new InvocationResult(
                        false,
                        $"Vision coordinates cannot execute '{command.Kind}'."));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Task.FromResult(new InvocationResult(false, ex.Message));
        }
    }
}
