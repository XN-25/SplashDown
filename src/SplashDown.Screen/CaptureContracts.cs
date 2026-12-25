using SplashDown.Core.Models;

namespace SplashDown.Screen;

public sealed record CapturedWindow(
    IntPtr Hwnd,
    string ProcessName,
    string Title,
    int X,
    int Y,
    int Width,
    int Height);

public sealed record CapturedFrame(
    byte[] PngBytes,
    int X,
    int Y,
    int Width,
    int Height,
    string ProcessName);

public interface IWindowProvider
{
    IReadOnlyList<CapturedWindow> Enumerate();

    CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter);
}

/// <summary>
/// Optional capability for a window provider that can bring a captured target
/// window to the foreground before synthesized input (key combos, scroll,
/// coordinate clicks) is delivered.
/// </summary>
public interface IWindowFocuser
{
    bool EnsureForeground(IntPtr hwnd);
}

/// <summary>
/// Measurement-only finding: a <see cref="UIElement"/> plus provenance and the
/// confidence reported by the measuring source (UIA or OCR). No semantic role
/// is inferred here; <see cref="UIElement.ControlType"/> is always the raw
/// source value.
/// </summary>
public record GroundedElement : UIElement
{
    public double Confidence { get; init; }
    public string Source { get; init; } = string.Empty;

    /// <summary>Optional compact UIA help text captured at measurement time.</summary>
    public string? HelpText { get; init; }

    /// <summary>Optional compact UIA state summary (Disabled/On/Off/Expanded/Collapsed/Value).</summary>
    public string? StateSummary { get; init; }

    /// <summary>Optional trimmed UIA AcceleratorKey (capped at 24 chars).</summary>
    public string? AcceleratorKey { get; init; }
}

/// <summary>
/// Normalized match returned by the on-demand deep <c>find_ui(query)</c> search.
/// Coordinates are normalized 0..1 relative to the captured frame.
/// </summary>
public sealed record UiElementMatch(
    UIElement Element,
    string Id,
    string Name,
    string? HelpText,
    string ControlType,
    string? State,
    double X,
    double Y);

/// <summary>
/// Optional on-demand deep UI search capability (up to 2000 elements / 1000ms)
/// invoked only by the explicit <c>find_ui(query)</c> tool so normal per-turn
/// grounding stays fast and compact.
/// </summary>
public interface IUiElementFinder
{
    IReadOnlyList<UiElementMatch> FindElements(
        IntPtr targetHwnd,
        string query,
        IReadOnlyList<UIElement>? fallbackOcrOrExisting,
        CapturedFrame frame,
        int maxResults = 12);
}

public static class GroundedElementExtensions
{
    public static double GetConfidence(this UIElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element is GroundedElement grounded ? grounded.Confidence : 0d;
    }

    public static string GetSource(this UIElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element is GroundedElement grounded ? grounded.Source : string.Empty;
    }
}
