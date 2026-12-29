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

    /// <summary>Optional cheap UIA FullDescription captured inside try/catch.</summary>
    public string? FullDescription { get; init; }

    /// <summary>Optional cheap UIA LabeledBy textual label captured inside try/catch.</summary>
    public string? LabeledBy { get; init; }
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
    double Y,
    string Source = "uia",
    string Region = "main",
    IReadOnlyList<string>? MatchedQueries = null,
    double Width = 0,
    double Height = 0,
    int? Tag = null);

/// <summary>
/// Optional on-demand deep UI search capability (up to 2000 elements / 1000ms)
/// invoked only by the explicit <c>find_ui(query|queries)</c> tool so normal
/// per-turn grounding stays fast and compact.
/// </summary>
public interface IUiElementFinder
{
    IReadOnlyList<UiElementMatch> FindElements(
        IntPtr targetHwnd,
        string query,
        IReadOnlyList<UIElement>? fallbackOcrOrExisting,
        CapturedFrame frame,
        int maxResults = 12);

    /// <summary>
    /// Multi-keyword parallel search. Implementations with OCR support run a
    /// deep UIA walk and screenshot OCR together; simple test doubles fall
    /// back to calling the legacy single-query method for each keyword.
    /// </summary>
    Task<IReadOnlyList<UiElementMatch>> FindElementsAsync(
        IntPtr targetHwnd,
        IReadOnlyList<string> queries,
        IReadOnlyList<UIElement>? fallbackOcrOrExisting,
        CapturedFrame frame,
        int maxResults = 12)
    {
        var results = new List<UiElementMatch>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in queries ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                continue;
            }

            var found = FindElements(targetHwnd, query, fallbackOcrOrExisting, frame, maxResults) ??
                        Array.Empty<UiElementMatch>();
            foreach (var match in found)
            {
                if (match is null)
                {
                    continue;
                }

                var key = !string.IsNullOrWhiteSpace(match.Id)
                    ? match.Id
                    : $"{match.Name}|{Math.Round(match.X * 1000)}|{Math.Round(match.Y * 1000)}";
                if (!seen.Add(key))
                {
                    continue;
                }

                var matched = match.MatchedQueries is { Count: > 0 }
                    ? match.MatchedQueries
                    : new[] { query.Trim() };
                results.Add(match with { MatchedQueries = matched });
                if (results.Count >= maxResults)
                {
                    return Task.FromResult<IReadOnlyList<UiElementMatch>>(results);
                }
            }
        }

        return Task.FromResult<IReadOnlyList<UiElementMatch>>(results);
    }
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
