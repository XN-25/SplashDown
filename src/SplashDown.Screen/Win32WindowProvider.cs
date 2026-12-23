using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SplashDown.Screen;

/// <summary>
/// Enumerates top-level windows and captures a single target window (by HWND)
/// only. Never captures the desktop or a region spanning multiple windows.
/// Excluded processes/titles are filtered before selection and capture.
/// </summary>
public class Win32WindowProvider : IWindowProvider, IForegroundWindowSource, IWindowFocuser
{
    private const uint PwRenderFullContent = 0x00000002;
    private const uint BiRgb = 0;
    private const uint DibRgbColors = 0;
    private const uint Srccopy = 0x00CC0020;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const int SwRestore = 9;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;

    /// <summary>Minimum width of a real, usable app window.</summary>
    public const int MinUsableWindowWidth = 200;

    /// <summary>Minimum height of a real, usable app window.</summary>
    public const int MinUsableWindowHeight = 150;

    /// <summary>
    /// Minimum encoded PNG size. Anything smaller (for example an 82-byte
    /// blank frame from a cloaked helper window) is a ghost capture, not a
    /// real screenshot.
    /// </summary>
    public const int MinUsableCaptureBytes = 1024;


    private readonly ExclusionList _exclusion;
    private readonly bool _includeMinimized;
    private readonly string _ownProcessName;

    public Win32WindowProvider(ExclusionList? exclusion = null, bool includeMinimized = false)
    {
        _exclusion = exclusion ?? new ExclusionList();
        _includeMinimized = includeMinimized;
        try
        {
            _ownProcessName = Process.GetCurrentProcess().ProcessName;
        }
        catch
        {
            _ownProcessName = string.Empty;
        }
    }

    public ExclusionList Exclusion => _exclusion;

    public virtual IReadOnlyList<CapturedWindow> Enumerate()
    {
        var foreground = GetForegroundHwnd();
        var windows = new List<CapturedWindow>();

        foreach (var window in EnumerateRaw())
        {
            if (window is null)
            {
                continue;
            }

            if (!IsUsableWindow(window))
            {
                continue;
            }

            if (_exclusion.IsExcluded(window))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(_ownProcessName) &&
                string.Equals(
                    window.ProcessName,
                    _ownProcessName,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            windows.Add(window);
        }

        // Foreground window first, then Z-order from EnumWindows.
        return windows
            .OrderBy(window => window.Hwnd == foreground && foreground != IntPtr.Zero ? 0 : 1)
            .ToList();
    }

    public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var windows = Enumerate();
        if (windows.Count == 0)
        {
            return null;
        }

        var foreground = GetForegroundHwnd();
        IEnumerable<CapturedWindow> ordered = foreground != IntPtr.Zero
            ? windows.OrderBy(window => window.Hwnd == foreground ? 0 : 1)
            : windows;

        // A candidate can match the filter yet capture blank (an 82-byte
        // empty frame from a cloaked/helper window). Never return that ghost
        // frame: skip it and try the next usable candidate.
        foreach (var target in ordered)
        {
            if (_exclusion.IsExcluded(target) || !Matches(filter, target))
            {
                continue;
            }

            var pngBytes = CaptureWindowBytes(target);
            if (pngBytes is null || pngBytes.Length < MinUsableCaptureBytes)
            {
                continue;
            }

            return new CapturedFrame(
                pngBytes,
                target.X,
                target.Y,
                target.Width,
                target.Height,
                target.ProcessName);
        }

        return null;
    }

    public virtual IntPtr GetForegroundHwnd() => GetForegroundWindow();

    /// <summary>
    /// Brings a captured target window to the foreground before synthesized
    /// input so key combos and clicks land in the intended app rather than
    /// SplashDown's own HUD or the desktop. Refuses excluded/own windows.
    /// </summary>
    public bool EnsureForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return false;
        }

        // TryDescribeWindow returns false for our own process and untitled
        // helper windows, so SplashDown's own HUD can never be focused here.
        if (!TryDescribeWindow(hwnd, out var window) || _exclusion.IsExcluded(window))
        {
            return false;
        }

        if (GetForegroundWindow() == hwnd)
        {
            return true;
        }

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SwRestore);
        }

        var currentThread = GetCurrentThreadId();
        var foreground = GetForegroundWindow();
        var foregroundThread = foreground != IntPtr.Zero
            ? GetWindowThreadProcessId(foreground, out _)
            : 0u;
        var attached = false;
        if (foregroundThread != 0 && foregroundThread != currentThread)
        {
            attached = AttachThreadInput(currentThread, foregroundThread, true);
        }

        try
        {
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        return GetForegroundWindow() == hwnd;
    }

    /// <summary>
    /// Raw OS window enumeration (visible, optionally minimized, not cloaked).
    /// Overridden in tests to supply synthetic windows.
    /// </summary>
    protected virtual IEnumerable<CapturedWindow> EnumerateRaw()
    {
        var windows = new List<CapturedWindow>();

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            if (!_includeMinimized && IsIconic(hwnd))
            {
                return true;
            }

            if (IsCloaked(hwnd))
            {
                return true;
            }

            if (TryDescribeWindow(hwnd, out var window))
            {
                windows.Add(window);
            }

            return true;
        }, IntPtr.Zero);

        return windows;
    }

    /// <summary>
    /// Captures only the pixels of <paramref name="window"/>'s HWND. Overridden
    /// in tests so no real screen pixels are ever captured.
    /// </summary>
    protected virtual byte[]? CaptureWindowBytes(CapturedWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return CaptureHwndPng(window.Hwnd, window.Width, window.Height);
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

    /// <summary>
    /// A window is usable only when it is big enough to be a real app,
    /// not DWM-cloaked and not a tool palette.
    /// </summary>
    private bool IsUsableWindow(CapturedWindow window)
    {
        if (window.Width < MinUsableWindowWidth ||
            window.Height < MinUsableWindowHeight)
        {
            return false;
        }

        if (IsWindowCloaked(window.Hwnd))
        {
            return false;
        }

        return !IsToolWindow(window.Hwnd);
    }

    /// <summary>
    /// Windows 11 keeps hidden UWP/Search/Start hosts "visible" while they are
    /// cloaked, so IsWindowVisible alone is not enough. Overridden in tests.
    /// </summary>
    protected virtual bool IsWindowCloaked(IntPtr hwnd)
    {
        return IsCloaked(hwnd);
    }

    /// <summary>Tooltips and floating helper palettes carry WS_EX_TOOLWINDOW. Overridden in tests.</summary>
    protected virtual bool IsToolWindow(IntPtr hwnd)
    {
        try
        {
            var extendedStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            return (extendedStyle & WsExToolWindow) != 0;
        }
        catch
        {
            return false;
        }
    }

    private bool TryDescribeWindow(IntPtr hwnd, out CapturedWindow window)
    {
        window = null!;

        var length = GetWindowTextLength(hwnd);
        if (length <= 0)
        {
            // Untitled top-level windows are generally hidden helper/shell surfaces.
            return false;
        }

        var titleBuilder = new StringBuilder(length + 1);
        _ = GetWindowText(hwnd, titleBuilder, titleBuilder.Capacity);
        var title = titleBuilder.ToString();

        if (!TryGetWindowBounds(hwnd, out var bounds))
        {
            return false;
        }

        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;
        if (width < MinUsableWindowWidth || height < MinUsableWindowHeight)
        {
            return false;
        }

        if (IsWindowCloaked(hwnd) || IsToolWindow(hwnd))
        {
            return false;
        }

        _ = GetWindowThreadProcessId(hwnd, out var processId);
        if (processId == 0 || processId == Environment.ProcessId)
        {
            return false;
        }

        string processName;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            processName = process.ProcessName;
        }
        catch
        {
            return false;
        }

        window = new CapturedWindow(
            hwnd,
            processName,
            title,
            bounds.Left,
            bounds.Top,
            width,
            height);
        return true;
    }

    private static bool TryGetWindowBounds(IntPtr hwnd, out RECT bounds)
    {
        if (DwmGetWindowAttribute(
                hwnd,
                DwmwaExtendedFrameBounds,
                out bounds,
                Marshal.SizeOf<RECT>()) == 0 &&
            bounds.Right > bounds.Left &&
            bounds.Bottom > bounds.Top)
        {
            return true;
        }

        return GetWindowRect(hwnd, out bounds);
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0)
            {
                return cloaked != 0;
            }
        }
        catch
        {
            // dwmapi missing or older OS: treat as not cloaked.
        }

        return false;
    }

    private static byte[]? CaptureHwndPng(IntPtr hwnd, int width, int height)
    {
        if (hwnd == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return null;
        }

        // Primary: Windows.Graphics.Capture for this HWND only.
        var captured = GraphicsCaptureBackend.TryCapture(hwnd);
        if (captured is not null && captured.Length > 0)
        {
            return captured;
        }

        // Fallback: PrintWindow / window DC for this HWND only.
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        var memoryDc = CreateCompatibleDC(screenDc);
        var windowDc = IntPtr.Zero;
        var hBitmap = IntPtr.Zero;
        var previousObject = IntPtr.Zero;

        try
        {
            if (memoryDc == IntPtr.Zero)
            {
                return null;
            }

            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb,
                    biSizeImage = (uint)(width * height * 4)
                }
            };

            hBitmap = CreateDIBSection(
                memoryDc,
                ref info,
                DibRgbColors,
                out var bits,
                IntPtr.Zero,
                0);
            if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            previousObject = SelectObject(memoryDc, hBitmap);
            if (previousObject == IntPtr.Zero || previousObject == new IntPtr(-1))
            {
                return null;
            }

            // Per-HWND rendering only. PW_RENDERFULLCONTENT handles DWM-composed
            // windows; retry without the flag and finally use the window DC.
            var rendered = PrintWindow(hwnd, memoryDc, PwRenderFullContent);
            if (!rendered)
            {
                rendered = PrintWindow(hwnd, memoryDc, 0);
            }

            if (!rendered)
            {
                windowDc = GetWindowDC(hwnd);
                if (windowDc != IntPtr.Zero)
                {
                    rendered = BitBlt(memoryDc, 0, 0, width, height, windowDc, 0, 0, Srccopy);
                }
            }

            if (!rendered)
            {
                return null;
            }

            var length = checked(width * height * 4);
            var bgra = new byte[length];
            Marshal.Copy(bits, bgra, 0, length);

            // Convert BGRA (alpha from DIB is not reliable) to opaque RGBA.
            for (var i = 0; i < length; i += 4)
            {
                var blue = bgra[i];
                var green = bgra[i + 1];
                var red = bgra[i + 2];
                bgra[i] = red;
                bgra[i + 1] = green;
                bgra[i + 2] = blue;
                bgra[i + 3] = 0xFF;
            }

            return PngEncoder.EncodeRgba(bgra, width, height);
        }
        finally
        {
            if (previousObject != IntPtr.Zero && previousObject != new IntPtr(-1))
            {
                SelectObject(memoryDc, previousObject);
            }

            if (windowDc != IntPtr.Zero)
            {
                ReleaseDC(hwnd, windowDc);
            }

            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }

            if (memoryDc != IntPtr.Zero)
            {
                DeleteDC(memoryDc);
            }

            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc enumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
    {
        return IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        IntPtr hWnd,
        int dwAttribute,
        out RECT pvAttribute,
        int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        IntPtr hWnd,
        int dwAttribute,
        out int pvAttribute,
        int cbAttribute);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint flags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr bits,
        IntPtr section,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int width,
        int height,
        IntPtr hdcSrc,
        int xSrc,
        int ySrc,
        uint rop);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }
}

/// <summary>Optional capability for providers that can report the foreground HWND.</summary>
public interface IForegroundWindowSource
{
    IntPtr GetForegroundHwnd();
}
