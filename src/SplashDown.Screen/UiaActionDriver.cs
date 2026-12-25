using System.Runtime.InteropServices;
using System.Windows.Automation;
using Point = System.Windows.Point;
using UIElement = SplashDown.Core.Models.UIElement;

namespace SplashDown.Screen;

/// <summary>
/// Direct UI Automation action helper. Pure offline-safe availability checks
/// plus a fail-closed invocation helper that never throws: an unsupported
/// pattern returns false so the automation executor can fall back to
/// synthesized input.
/// </summary>
public static class UiaActionDriver
{
    private static readonly HashSet<string> ClickableControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button",
        "MenuItem",
        "TabItem",
        "CheckBox",
        "RadioButton",
        "Hyperlink",
        "Link",
        "ListItem",
        "ComboBox"
    };

    /// <summary>
    /// True when the target is a clickable/selectable UIA control with a
    /// finite positive bounding box.
    /// </summary>
    public static bool CanInvokeClick(UIElement? target)
    {
        if (target is null)
        {
            return false;
        }

        if (!ClickableControlTypes.Contains(NormalizeControlType(target.ControlType)))
        {
            return false;
        }

        var box = target.BoundingBox;
        return box is not null &&
               double.IsFinite(box.X) &&
               double.IsFinite(box.Y) &&
               double.IsFinite(box.Width) &&
               double.IsFinite(box.Height) &&
               box.Width > 0 &&
               box.Height > 0;
    }

    /// <summary>
    /// Locates the live AutomationElement at the target center (verifying a
    /// matching Name or AutomationId when available, or searching the
    /// foreground window by AutomationId) and invokes the first supported
    /// pattern in priority order: Invoke, Toggle, SelectionItem, then
    /// ExpandCollapse.
    /// </summary>
    public static bool TryInvokeClick(UIElement? target)
    {
        if (!CanInvokeClick(target))
        {
            return false;
        }

        try
        {
            var box = target!.BoundingBox;
            var center = new Point(
                box.X + (box.Width / 2d),
                box.Y + (box.Height / 2d));
            if (!double.IsFinite(center.X) || !double.IsFinite(center.Y))
            {
                return false;
            }

            var element = FindTargetElement(target, center);
            if (element is null)
            {
                return false;
            }

            return InvokeFirstSupportedPattern(element);
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch
        {
            // UIA can throw COM/timeout exceptions for elevated or closing
            // windows. Never let a failed convenience invoke crash an action.
            return false;
        }
    }

    private static AutomationElement? FindTargetElement(UIElement target, Point center)
    {
        var name = (target.Name ?? string.Empty).Trim();
        var id = (target.Id ?? string.Empty).Trim();
        var hasName = name.Length > 0;
        // uia-N ids are synthetic measurement ids, not real AutomationIds.
        var hasId = id.Length > 0 &&
                    !id.StartsWith("uia-", StringComparison.OrdinalIgnoreCase);

        AutomationElement? hit = null;
        try
        {
            hit = AutomationElement.FromPoint(center);
        }
        catch
        {
            hit = null;
        }

        if (hit is not null)
        {
            if (MatchesTarget(hit, name, id, hasName, hasId))
            {
                return hit;
            }

            var ancestor = hit;
            for (var depth = 0; depth < 6; depth++)
            {
                try
                {
                    ancestor = TreeWalker.ControlViewWalker.GetParent(ancestor);
                }
                catch
                {
                    ancestor = null;
                }

                if (ancestor is null)
                {
                    break;
                }

                if (MatchesTarget(ancestor, name, id, hasName, hasId))
                {
                    return ancestor;
                }
            }

            if (!hasName && !hasId)
            {
                return hit;
            }
        }

        return hasId ? FindByAutomationIdInForeground(id) : null;
    }

    private static bool MatchesTarget(
        AutomationElement element,
        string name,
        string id,
        bool hasName,
        bool hasId)
    {
        try
        {
            var current = element.Current;
            if (hasName &&
                string.Equals(
                    (current.Name ?? string.Empty).Trim(),
                    name,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (hasId &&
                string.Equals(
                    (current.AutomationId ?? string.Empty).Trim(),
                    id,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
            // Element disappeared or is not readable.
        }

        return false;
    }

    private static AutomationElement? FindByAutomationIdInForeground(string id)
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return null;
            }

            var root = AutomationElement.FromHandle(hwnd);
            if (root is null)
            {
                return null;
            }

            return root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, id));
        }
        catch
        {
            return null;
        }
    }

    private static bool InvokeFirstSupportedPattern(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) &&
                pattern is InvokePattern invoke)
            {
                invoke.Invoke();
                return true;
            }
        }
        catch
        {
            // Pattern not supported or element became unavailable; try next.
        }

        try
        {
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern) &&
                pattern is TogglePattern toggle)
            {
                toggle.Toggle();
                return true;
            }
        }
        catch
        {
        }

        try
        {
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) &&
                pattern is SelectionItemPattern selection)
            {
                selection.Select();
                return true;
            }
        }
        catch
        {
        }

        try
        {
            if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var pattern) &&
                pattern is ExpandCollapsePattern expandCollapse)
            {
                if (expandCollapse.Current.ExpandCollapseState == ExpandCollapseState.Expanded)
                {
                    expandCollapse.Collapse();
                }
                else
                {
                    expandCollapse.Expand();
                }

                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static string NormalizeControlType(string? controlType)
    {
        if (string.IsNullOrWhiteSpace(controlType))
        {
            return string.Empty;
        }

        var trimmed = controlType.Trim();
        const string prefix = "ControlType.";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..]
            : trimmed;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}
