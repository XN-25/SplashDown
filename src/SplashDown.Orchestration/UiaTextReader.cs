using System.Windows.Automation;
using SplashDown.Core.Models;

namespace SplashDown.Orchestration;

/// <summary>
/// Reads text and bounds from the currently focused UI Automation element so
/// type/click actions can be verified against real UI state.
/// </summary>
public interface IUiaTextReader
{
    bool TryReadFocusedText(out string text);

    bool TryReadFocusedBounds(out BoundingBox bounds);
}

/// <summary>
/// Windows UI Automation client used for post-action verification. It only
/// reads state (ValuePattern/TextPattern/Name) and never mutates the UI.
/// </summary>
public sealed class UiaTextReader : IUiaTextReader{
    /// <summary>
    /// Best-effort compact label for the currently focused control. UIA can
    /// throw when focus changes during a read, so this helper always fails
    /// closed to null and caps the combined label at 64 characters.
    /// </summary>
    public (string Name, string ControlType)? ReadFocusedControl()
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null)
            {
                return null;
            }

            var name = focused.Current.Name ?? string.Empty;
            var controlType = (focused.Current.ControlType?.ProgrammaticName ?? string.Empty)
                .Replace("ControlType.", string.Empty, StringComparison.OrdinalIgnoreCase);
            name = Compact(name, 42);
            controlType = Compact(controlType, 14);
            return name.Length == 0 && controlType.Length == 0
                ? null
                : (name, controlType);
        }
        catch
        {
            return null;
        }
    }

    private static string Compact(string value, int maxLength)
    {
        var compact = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= maxLength ? compact : compact[..maxLength].TrimEnd();
    }

    public bool TryReadFocusedText(out string text)
    {
        text = string.Empty;
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null)
            {
                return false;
            }

            if (focused.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern))
            {
                text = ((ValuePattern)valuePattern).Current.Value ?? string.Empty;
                return true;
            }

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out var textPattern))
            {
                text = ((TextPattern)textPattern).DocumentRange.GetText(-1) ?? string.Empty;
                return true;
            }

            text = focused.Current.Name ?? string.Empty;
            return text.Length > 0;
        }
        catch
        {
            // UIA can throw when the focused window disappears mid-read.
            return false;
        }
    }

    public bool TryReadFocusedBounds(out BoundingBox bounds)
    {
        bounds = new BoundingBox();
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null)
            {
                return false;
            }

            var rect = focused.Current.BoundingRectangle;
            if (rect.IsEmpty ||
                !double.IsFinite(rect.X) ||
                !double.IsFinite(rect.Y) ||
                !double.IsFinite(rect.Width) ||
                !double.IsFinite(rect.Height))
            {
                return false;
            }

            bounds = new BoundingBox
            {
                X = rect.X,
                Y = rect.Y,
                Width = rect.Width,
                Height = rect.Height
            };
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Real UIA state snapshot for post-condition verification. It reads the
/// focused window's control tree (bounded) and returns measurement-only
/// elements; it never invokes patterns or mutates state.
/// </summary>
public sealed class UiaStateProbe : IUiaStateProbe
{
    private const int MaxElements = 400;
    private const int MaxDepth = 12;

    public IReadOnlyList<UIElement> Read(byte[] pngBytes)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null)
            {
                return Array.Empty<UIElement>();
            }

            var walker = TreeWalker.ControlViewWalker;
            var window = focused;
            for (var depth = 0; depth < MaxDepth; depth++)
            {
                var parent = walker.GetParent(window);
                if (parent is null || parent == AutomationElement.RootElement)
                {
                    break;
                }

                window = parent;
            }

            var elements = new List<UIElement>();
            Collect(window, walker, elements, depth: 0);
            return elements;
        }
        catch
        {
            // UIA is best-effort; verification falls back to pixel semantics.
            return Array.Empty<UIElement>();
        }
    }

    private static void Collect(
        AutomationElement element,
        TreeWalker walker,
        List<UIElement> elements,
        int depth)
    {
        if (elements.Count >= MaxElements || depth > MaxDepth)
        {
            return;
        }

        try
        {
            var current = element.Current;
            var rect = current.BoundingRectangle;
            var controlType = current.ControlType?.ProgrammaticName ?? string.Empty;
            var id = string.IsNullOrWhiteSpace(current.AutomationId)
                ? $"{controlType}-{elements.Count}"
                : current.AutomationId;

            elements.Add(new UIElement
            {
                Id = id,
                Name = current.Name ?? string.Empty,
                ControlType = controlType,
                BoundingBox = new BoundingBox
                {
                    X = double.IsFinite(rect.X) ? rect.X : 0d,
                    Y = double.IsFinite(rect.Y) ? rect.Y : 0d,
                    Width = double.IsFinite(rect.Width) ? Math.Max(0d, rect.Width) : 0d,
                    Height = double.IsFinite(rect.Height) ? Math.Max(0d, rect.Height) : 0d
                }
            });

            var child = walker.GetFirstChild(element);
            while (child is not null && elements.Count < MaxElements)
            {
                Collect(child, walker, elements, depth + 1);
                child = walker.GetNextSibling(child);
            }
        }
        catch
        {
            // Skip elements that disappear mid-walk.
        }
    }
}
