using SplashDown.Core.Models;

namespace SplashDown.Screen;

/// <summary>
/// Orchestrates per-window capture + measurement-only grounding:
/// capture one non-excluded target HWND -> UIA measurement for that HWND ->
/// existing OCR mapper on the captured frame -> UIA-first merge.
/// </summary>
public sealed class GroundingService
{
    private readonly IWindowProvider _windowProvider;
    private readonly UiaGrounder _uiaGrounder;
    private readonly ScreenMapper _screenMapper;
    private readonly GroundingMerger _merger;
    private readonly ExclusionList _exclusion;
    private readonly Func<CapturedWindow, bool>? _targetFilter;

    public GroundingService(
        IWindowProvider windowProvider,
        IUiaSource uiaSource,
        IOcrProcessor ocrProcessor,
        ExclusionList? exclusionList = null,
        GroundingMerger? merger = null,
        Func<CapturedWindow, bool>? targetFilter = null)
    {
        _windowProvider = windowProvider ?? throw new ArgumentNullException(nameof(windowProvider));
        _uiaGrounder = new UiaGrounder(uiaSource ?? throw new ArgumentNullException(nameof(uiaSource)));
        _screenMapper = new ScreenMapper(ocrProcessor ?? throw new ArgumentNullException(nameof(ocrProcessor)));
        _exclusion = exclusionList ?? new ExclusionList();
        _merger = merger ?? new GroundingMerger();
        _targetFilter = targetFilter;
    }

    public async Task<(CapturedFrame Frame, IReadOnlyList<UIElement> Elements)> GroundAsync(
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var candidates = _windowProvider
            .Enumerate()
            .Where(window => window is not null)
            .Where(window => !_exclusion.IsExcluded(window))
            .Where(window => _targetFilter is null || Matches(_targetFilter, window))
            .ToList();

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                "No capturable, non-excluded target window was found.");
        }

        // Prefer the real foreground window when the provider knows it;
        // otherwise trust the provider's enumeration order (foreground first).
        CapturedWindow? target = null;
        if (_windowProvider is IForegroundWindowSource foregroundSource)
        {
            var foregroundHwnd = foregroundSource.GetForegroundHwnd();
            if (foregroundHwnd != IntPtr.Zero)
            {
                target = candidates.FirstOrDefault(window => window.Hwnd == foregroundHwnd);
            }
        }

        target ??= candidates[0];

        ct.ThrowIfCancellationRequested();

        var frame = _windowProvider.CaptureTarget(
            window => window.Hwnd == target.Hwnd && !_exclusion.IsExcluded(window));
        if (frame is null)
        {
            throw new InvalidOperationException(
                $"Target window '{target.Title}' could not be captured.");
        }

        ct.ThrowIfCancellationRequested();

        var uia = _uiaGrounder.Ground(target.Hwnd);

        ct.ThrowIfCancellationRequested();

        var ocr = await _screenMapper.MapAsync(frame.PngBytes).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        var merged = _merger.Merge(uia, ocr);
        return (frame, merged);
    }

    private static bool Matches(Func<CapturedWindow, bool> filter, CapturedWindow window)
    {
        try
        {
            return filter(window);
        }
        catch
        {
            return false;
        }
    }
}
