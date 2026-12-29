using System.Diagnostics;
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
    private readonly Action<string>? _timingLog;

    public GroundingService(
        IWindowProvider windowProvider,
        IUiaSource uiaSource,
        IOcrProcessor ocrProcessor,
        ExclusionList? exclusionList = null,
        GroundingMerger? merger = null,
        Func<CapturedWindow, bool>? targetFilter = null,
        Action<string>? timingLog = null)
    {
        _windowProvider = windowProvider ?? throw new ArgumentNullException(nameof(windowProvider));
        _uiaGrounder = new UiaGrounder(uiaSource ?? throw new ArgumentNullException(nameof(uiaSource)));
        _screenMapper = new ScreenMapper(ocrProcessor ?? throw new ArgumentNullException(nameof(ocrProcessor)));
        _exclusion = exclusionList ?? new ExclusionList();
        _merger = merger ?? new GroundingMerger();
        _targetFilter = targetFilter;
        _timingLog = timingLog;
    }

    public async Task<(CapturedFrame Frame, IReadOnlyList<UIElement> Elements)> GroundAsync(
        CancellationToken ct = default,
        IntPtr preferredHwnd = default)
    {
        var totalWatch = Stopwatch.StartNew();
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

        // When the orchestrator already captured a target frame, ground that
        // exact HWND so UIA/OCR stay on the same window as the screenshot.
        CapturedWindow? target = null;
        if (preferredHwnd != IntPtr.Zero)
        {
            target = candidates.FirstOrDefault(window => window.Hwnd == preferredHwnd);
        }

        // Otherwise prefer the real foreground window when the provider knows
        // it; else trust the provider's enumeration order (foreground first).
        if (target is null && _windowProvider is IForegroundWindowSource foregroundSource)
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

        // UIA (COM tree walk) and OCR (WinRT decoder) are independent over the
        // same captured frame; run them together so startup latency is the
        // slower of the two instead of the sum. UIA is synchronous so it runs
        // on a worker thread while OCR maps asynchronously.
        var uiaMs = 0d;
        var ocrMs = 0d;
        var uiaTask = Task.Run(() =>
        {
            var watch = Stopwatch.StartNew();
            try
            {
                return _uiaGrounder.Ground(target.Hwnd);
            }
            finally
            {
                watch.Stop();
                uiaMs = watch.Elapsed.TotalMilliseconds;
            }
        });
        async Task<IReadOnlyList<UIElement>> MapOcrAndMeasureAsync()
        {
            var watch = Stopwatch.StartNew();
            try
            {
                return await _screenMapper.MapAsync(frame.PngBytes).ConfigureAwait(false);
            }
            finally
            {
                watch.Stop();
                ocrMs = watch.Elapsed.TotalMilliseconds;
            }
        }

        var ocrTask = MapOcrAndMeasureAsync();
        await Task.WhenAll(uiaTask, ocrTask).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        var mergeWatch = Stopwatch.StartNew();
        var merged = _merger.Merge(uiaTask.Result, ocrTask.Result);
        mergeWatch.Stop();
        totalWatch.Stop();
        try
        {
            _timingLog?.Invoke(
                $"uia={uiaMs:0}ms ocr={ocrMs:0}ms merge={mergeWatch.Elapsed.TotalMilliseconds:0}ms " +
                $"total={totalWatch.Elapsed.TotalMilliseconds:0}ms elements={merged.Count}");
        }
        catch
        {
            // Diagnostics must not change the grounding result.
        }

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
