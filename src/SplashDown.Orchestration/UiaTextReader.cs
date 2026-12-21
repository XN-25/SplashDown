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
public sealed class UiaTextReader : IUiaTextReader
{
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
