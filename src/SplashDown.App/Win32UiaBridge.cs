using SplashDown.Automation;
using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.App;

/// <summary>
/// Production UIA bridge: uses the real Windows UI Automation patterns from
/// <see cref="UiaActionDriver"/> for clickable controls. Failures are
/// swallowed so <see cref="SplashDown.Automation.ActionExecutor"/> can fall
/// back to synthesized input.
/// </summary>
public sealed class Win32UiaBridge : IUiaProbe, IUiaBridge
{
    public bool IsUiaAvailable(UIElement? target)
    {
        try
        {
            return UiaActionDriver.CanInvokeClick(target);
        }
        catch
        {
            return false;
        }
    }

    public Task<bool> InvokeAsync(SafeCommand command, UIElement target, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(ct);
        }

        if (command is null || target is null)
        {
            return Task.FromResult(false);
        }

        try
        {
            return Task.FromResult(UiaActionDriver.TryInvokeClick(target));
        }
        catch
        {
            return Task.FromResult(false);
        }
    }
}
