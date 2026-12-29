using System.Globalization;
using SplashDown.Core.Models;

namespace SplashDown.Screen;

public enum UiRegionKind
{
    ActiveMenuOrPopup,
    MainContent,
    Sidebar,
    TopBar
}

/// <summary>
/// Shared spatial region and element-identity helpers used by the numbered
/// tag table, the annotator ranking, and find_ui results so every surface
/// agrees on what is a popup, top bar, sidebar, or main content.
/// </summary>
public static class UiRegionClassifier
{
    public const double SidebarWidthFraction = 0.28d;
    public const double TopBarHeightFraction = 0.12d;

    private static readonly string[] PopupHints =
    [
        "MenuItem",
        "Menu",
        "Popup",
        "Dialog",
        "Modal"
    ];

    public static bool IsActiveMenuOrPopup(UIElement element)
    {
        if (element is null)
        {
            return false;
        }

        var controlType = element.ControlType ?? string.Empty;
        foreach (var hint in PopupHints)
        {
            if (controlType.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var state = (element as GroundedElement)?.StateSummary ?? string.Empty;
        return state.Contains("Modal", StringComparison.OrdinalIgnoreCase) ||
               state.Contains("Expanded", StringComparison.OrdinalIgnoreCase) &&
               controlType.Contains("Menu", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Normalized local center and box for an element relative to the frame.
    /// UIA boxes are screen pixels; OCR boxes are frame-local.
    /// </summary>
    public static bool TryGetNormalizedBox(
        UIElement element,
        CapturedFrame? frame,
        out double left,
        out double top,
        out double right,
        out double bottom)
    {
        left = 0;
        top = 0;
        right = 0;
        bottom = 0;
        if (element?.BoundingBox is not { } box ||
            frame is null ||
            frame.Width <= 0 ||
            frame.Height <= 0)
        {
            return false;
        }

        if (!double.IsFinite(box.X) ||
            !double.IsFinite(box.Y) ||
            !double.IsFinite(box.Width) ||
            !double.IsFinite(box.Height))
        {
            return false;
        }

        var isOcr = string.Equals(
            element.GetSource(),
            "ocr",
            StringComparison.OrdinalIgnoreCase);
        var originX = isOcr ? 0d : frame.X;
        var originY = isOcr ? 0d : frame.Y;
        var localX = box.X - originX;
        var localY = box.Y - originY;
        left = Clamp01(localX / frame.Width);
        top = Clamp01(localY / frame.Height);
        right = Clamp01((localX + box.Width) / frame.Width);
        bottom = Clamp01((localY + box.Height) / frame.Height);
        return double.IsFinite(left) &&
               double.IsFinite(top) &&
               double.IsFinite(right) &&
               double.IsFinite(bottom);
    }

    public static UiRegionKind Classify(
        UIElement element,
        CapturedFrame? frame,
        bool hasSidebarCluster = true,
        IReadOnlySet<string>? newlyAppearedKeys = null)
    {
        if (IsActiveMenuOrPopup(element) ||
            (newlyAppearedKeys is not null &&
             newlyAppearedKeys.Count > 0 &&
             newlyAppearedKeys.Contains(UiElementIdentity.Key(element))))
        {
            return UiRegionKind.ActiveMenuOrPopup;
        }

        if (!TryGetNormalizedBox(element, frame, out var left, out var top, out var right, out var bottom))
        {
            return UiRegionKind.MainContent;
        }

        var centerX = (left + right) / 2d;
        var centerY = (top + bottom) / 2d;
        if (centerY < TopBarHeightFraction)
        {
            return UiRegionKind.TopBar;
        }

        if (hasSidebarCluster && centerX < SidebarWidthFraction)
        {
            return UiRegionKind.Sidebar;
        }

        return UiRegionKind.MainContent;
    }

    public static string ToWireName(UiRegionKind region)
    {
        return region switch
        {
            UiRegionKind.ActiveMenuOrPopup => "popup",
            UiRegionKind.Sidebar => "sidebar",
            UiRegionKind.TopBar => "top_bar",
            _ => "main"
        };
    }

    public static string ClassifyWireName(
        UIElement element,
        CapturedFrame? frame,
        bool hasSidebarCluster = true,
        IReadOnlySet<string>? newlyAppearedKeys = null)
    {
        return ToWireName(Classify(element, frame, hasSidebarCluster, newlyAppearedKeys));
    }

    public static bool HasSidebarCluster(
        IEnumerable<UIElement> elements,
        CapturedFrame? frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
        {
            return false;
        }

        foreach (var element in elements)
        {
            if (element is null || IsActiveMenuOrPopup(element))
            {
                continue;
            }

            if (!TryGetNormalizedBox(element, frame, out var left, out var top, out var right, out var bottom))
            {
                continue;
            }

            var centerX = (left + right) / 2d;
            var centerY = (top + bottom) / 2d;
            if (centerY >= TopBarHeightFraction && centerX < SidebarWidthFraction)
            {
                return true;
            }
        }

        return false;
    }

    private static double Clamp01(double value)
    {
        if (!double.IsFinite(value))
        {
            return 0d;
        }

        return Math.Clamp(value, 0d, 1d);
    }
}

/// <summary>
/// Stable per-element identity key used for diff-based "newly appeared"
/// ranking and popup sectioning.
/// </summary>
public static class UiElementIdentity
{
    public static string Key(UIElement element)
    {
        if (element is null)
        {
            return string.Empty;
        }

        var id = element.Id?.Trim();
        if (!string.IsNullOrEmpty(id))
        {
            return "id:" + id;
        }

        var box = element.BoundingBox;
        var bounds = box is null
            ? string.Empty
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{Math.Round(box.X)},{Math.Round(box.Y)},{Math.Round(box.Width)},{Math.Round(box.Height)}");
        return $"{element.ControlType}|{element.Name}|{bounds}";
    }
}
