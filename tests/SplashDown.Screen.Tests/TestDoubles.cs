using SplashDown.Core.Models;

namespace SplashDown.Screen.Tests;

internal static class TestBoxes
{
    public static BoundingBox Box(double x, double y, double width, double height)
    {
        return new BoundingBox { X = x, Y = y, Width = width, Height = height };
    }
}

internal sealed class FakeUiaSource : IUiaSource
{
    private readonly IReadOnlyList<UIElement> _elements;

    public FakeUiaSource(params UIElement[] elements)
    {
        _elements = elements;
    }

    public List<IntPtr> Calls { get; } = [];

    public IReadOnlyList<UIElement> Ground(IntPtr hwnd)
    {
        Calls.Add(hwnd);
        return _elements;
    }
}

internal sealed class FakeOcrProcessor : IOcrProcessor
{
    private readonly IReadOnlyList<OcrResult> _results;

    public FakeOcrProcessor(params OcrResult[] results)
    {
        _results = results;
    }

    public byte[]? LastReceivedBytes { get; private set; }

    public int CallCount { get; private set; }

    public Task<List<OcrResult>> ProcessAsync(byte[] imageBytes)
    {
        LastReceivedBytes = imageBytes;
        CallCount++;
        return Task.FromResult(_results.ToList());
    }
}

/// <summary>
/// In-memory provider used to test the capture contract and GroundingService
/// without touching OS windows or screen pixels.
/// </summary>
internal sealed class FakeWindowProvider : IWindowProvider, IForegroundWindowSource
{
    private readonly ExclusionList _exclusion;
    private readonly List<CapturedWindow> _windows;
    private readonly Dictionary<IntPtr, byte[]> _frames;

    public FakeWindowProvider(
        ExclusionList? exclusion = null,
        IEnumerable<CapturedWindow>? windows = null,
        Dictionary<IntPtr, byte[]>? frames = null)
    {
        _exclusion = exclusion ?? new ExclusionList();
        _windows = windows?.ToList() ?? [];
        _frames = frames ?? [];
    }

    public IntPtr ForegroundHwnd { get; set; }

    public List<IntPtr> CaptureRequests { get; } = [];

    public IReadOnlyList<CapturedWindow> Enumerate()
    {
        return _windows
            .Where(window => !_exclusion.IsExcluded(window))
            .OrderBy(window =>
                ForegroundHwnd != IntPtr.Zero && window.Hwnd == ForegroundHwnd ? 0 : 1)
            .ToList();
    }

    public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
    {
        CaptureRequests.Add(IntPtr.Zero);

        var windows = Enumerate();
        CapturedWindow? target = null;
        if (ForegroundHwnd != IntPtr.Zero)
        {
            target = windows.FirstOrDefault(
                window => window.Hwnd == ForegroundHwnd && filter(window));
        }

        target ??= windows.FirstOrDefault(window => filter(window));
        if (target is null || !_frames.TryGetValue(target.Hwnd, out var bytes))
        {
            return null;
        }

        CaptureRequests[^1] = target.Hwnd;
        return new CapturedFrame(
            bytes,
            target.X,
            target.Y,
            target.Width,
            target.Height,
            target.ProcessName);
    }

    public IntPtr GetForegroundHwnd() => ForegroundHwnd;
}

/// <summary>
/// Subclass of the real Win32 provider that overrides only OS enumeration and
/// pixel capture, so selection/exclusion logic runs for real without touching
/// any desktop window.
/// </summary>
internal sealed class TestableWin32WindowProvider : Win32WindowProvider
{
    private readonly IReadOnlyList<CapturedWindow> _rawWindows;
    private readonly IntPtr _foreground;

    public TestableWin32WindowProvider(
        IEnumerable<CapturedWindow> rawWindows,
        IntPtr foreground,
        ExclusionList? exclusion = null)
        : base(exclusion)
    {
        _rawWindows = rawWindows.ToList();
        _foreground = foreground;
    }

    public List<IntPtr> CapturedHwnds { get; } = [];

    public HashSet<IntPtr> CloakedHwnds { get; } = [];

    public HashSet<IntPtr> ToolWindowHwnds { get; } = [];

    /// <summary>Per-window capture payload override (null = capture failed).</summary>
    public Dictionary<IntPtr, byte[]?> CaptureOverrides { get; } = [];

    public override IntPtr GetForegroundHwnd() => _foreground;

    protected override IEnumerable<CapturedWindow> EnumerateRaw() => _rawWindows;

    protected override bool IsWindowCloaked(IntPtr hwnd) => CloakedHwnds.Contains(hwnd);

    protected override bool IsToolWindow(IntPtr hwnd) => ToolWindowHwnds.Contains(hwnd);

    /// <summary>Payload that encodes the HWND in its first 8 bytes, padded to a usable size.</summary>
    public static byte[] PayloadFor(IntPtr hwnd)
    {
        var payload = new byte[MinUsableCaptureBytes];
        BitConverter.GetBytes(hwnd.ToInt64()).CopyTo(payload, 0);
        return payload;
    }

    protected override byte[]? CaptureWindowBytes(CapturedWindow window)
    {
        CapturedHwnds.Add(window.Hwnd);
        if (CaptureOverrides.TryGetValue(window.Hwnd, out var overridden))
        {
            return overridden;
        }

        // Per-window payload encodes the HWND; no desktop frame exists here.
        return PayloadFor(window.Hwnd);
    }
}
