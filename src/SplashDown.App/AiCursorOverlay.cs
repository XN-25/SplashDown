using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SplashDown.App;

/// <summary>
/// Click-through, capture-excluded visual cursor feedback for synthesized
/// pointer actions. Renders a small layered popup window on its own background
/// thread using pure Win32 APIs (no OS cursor changes and no extra packages).
/// The window is marked WDA_EXCLUDEFROMCAPTURE so SplashDown's own screenshots
/// never include the blue ripple.
/// </summary>
public sealed class AiCursorOverlay : IDisposable
{
    private const int OverlaySize = 56;
    private const int RippleDurationMs = 380;
    private const int DragHoldMs = 380;
    private const int DragFadeMs = 220;
    private const int FrameIntervalMs = 16;

    private const uint WdaExcludeFromCapture = 0x00000011;

    private const uint WsPopup = 0x80000000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoActivate = 0x08000000;

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const uint UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;

    private const byte AccentR = 59;
    private const byte AccentG = 130;
    private const byte AccentB = 246;
    private const byte DotR = 219;
    private const byte DotG = 234;
    private const byte DotB = 254;

    private const int ErrorClassAlreadyExists = 1410;

    private static readonly object ClassGate = new();
    private static bool _classRegistered;
    private static readonly WndProcDelegate WindowProc = StaticWindowProc;

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly byte[] _pixels = new byte[OverlaySize * OverlaySize * 4];

    private Thread? _thread;
    private bool _disposed;
    private EffectMode _mode = EffectMode.None;
    private int _x;
    private int _y;
    private long _effectStartMs;
    private long _lastDragUpdateMs;

    /// <summary>
    /// Shows a pointer gesture at the exact physical screen pixel. Safe to
    /// call from any thread; never blocks the caller.
    /// </summary>
    public void ShowAction(int screenX, int screenY, string kind)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var now = Environment.TickCount64;
            _x = screenX;
            _y = screenY;

            if (string.Equals(kind, "drag", StringComparison.OrdinalIgnoreCase))
            {
                if (_mode != EffectMode.Drag)
                {
                    _effectStartMs = now;
                }

                _mode = EffectMode.Drag;
                _lastDragUpdateMs = now;
            }
            else
            {
                _mode = EffectMode.Ripple;
                _effectStartMs = now;
            }

            EnsureThreadLocked();
        }

        Signal();
    }

    /// <summary>Clears any active effect and hides the overlay. Never blocks.</summary>
    public void Hide()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _mode = EffectMode.None;
        }

        Signal();
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _mode = EffectMode.None;
            thread = _thread;
        }

        Signal();
        if (thread is not null && thread != Thread.CurrentThread)
        {
            try
            {
                thread.Join(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
                // Best-effort shutdown.
            }
        }

        if (thread is null || !thread.IsAlive)
        {
            try
            {
                _wake.Dispose();
            }
            catch
            {
                // Already disposed.
            }
        }
    }

    private void EnsureThreadLocked()
    {
        if (_thread is not null && _thread.IsAlive)
        {
            return;
        }

        try
        {
            var thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "SplashDown AI Cursor Overlay"
            };
            _thread = thread;
            thread.Start();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown overlay thread failed: {ex.GetType().Name}");
        }
    }

    private void Signal()
    {
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // Overlay is shutting down.
        }
    }

    private void RunLoop()
    {
        OverlayResources? resources = null;
        try
        {
            resources = CreateResources();
            if (resources is null)
            {
                return;
            }

            while (true)
            {
                EffectMode mode;
                int x;
                int y;
                long startMs;
                long lastDragMs;

                lock (_gate)
                {
                    if (_disposed)
                    {
                        break;
                    }

                    mode = _mode;
                    x = _x;
                    y = _y;
                    startMs = _effectStartMs;
                    lastDragMs = _lastDragUpdateMs;
                }

                if (mode == EffectMode.None)
                {
                    HideWindow(resources);
                    _wake.WaitOne();
                    continue;
                }

                var now = Environment.TickCount64;
                if (mode == EffectMode.Ripple)
                {
                    var elapsed = now - startMs;
                    if (elapsed >= RippleDurationMs)
                    {
                        ClearIfSame(EffectMode.Ripple, startMs, 0);
                        HideWindow(resources);
                        continue;
                    }

                    RenderRipple(elapsed);
                    UpdateWindow(resources, x, y);
                }
                else
                {
                    var sinceUpdate = now - lastDragMs;
                    if (sinceUpdate >= DragHoldMs + DragFadeMs)
                    {
                        ClearIfSame(EffectMode.Drag, 0, lastDragMs);
                        HideWindow(resources);
                        continue;
                    }

                    var fadeOut = sinceUpdate <= DragHoldMs
                        ? 1d
                        : 1d - ((sinceUpdate - DragHoldMs) / (double)DragFadeMs);
                    var fadeIn = Math.Clamp((now - startMs) / 70d, 0d, 1d);
                    RenderDrag(Math.Clamp(fadeOut, 0d, 1d) * fadeIn);
                    UpdateWindow(resources, x, y);
                }

                _wake.WaitOne(FrameIntervalMs);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown overlay loop failed: {ex.GetType().Name}");
        }
        finally
        {
            resources?.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread))
                {
                    _thread = null;
                }
            }
        }
    }

    private void ClearIfSame(EffectMode mode, long startMs, long lastDragMs)
    {
        lock (_gate)
        {
            if (_mode != mode)
            {
                return;
            }

            if (mode == EffectMode.Ripple && _effectStartMs != startMs)
            {
                return;
            }

            if (mode == EffectMode.Drag && _lastDragUpdateMs != lastDragMs)
            {
                return;
            }

            _mode = EffectMode.None;
        }
    }

    private void RenderRipple(double elapsedMs)
    {
        var t = Math.Clamp(elapsedMs / RippleDurationMs, 0d, 1d);
        var ease = 1d - Math.Pow(1d - t, 3d);
        var radius = 5d + (19d * ease);
        var thickness = 2.8d - t;
        var fade = Math.Pow(1d - t, 1.4d) * 0.95d;
        var dotRadius = 3.4d * (1d - (0.35d * t));
        var dotFade = 1d - (0.85d * t);

        RenderFrame(radius, thickness, fade, dotRadius, dotFade, glowScale: 1d);
    }

    private void RenderDrag(double opacity)
    {
        if (opacity <= 0d)
        {
            Array.Clear(_pixels, 0, _pixels.Length);
            return;
        }

        RenderFrame(
            radius: 14.5d,
            thickness: 2.4d,
            fade: opacity * 0.82d,
            dotRadius: 3.0d,
            dotFade: opacity * 0.9d,
            glowScale: 0.75d);
    }

    private void RenderFrame(
        double radius,
        double thickness,
        double fade,
        double dotRadius,
        double dotFade,
        double glowScale)
    {
        const double center = OverlaySize / 2d;
        var haloWidth = 2.1d;
        var haloStrength = 0.38d * glowScale;

        for (var py = 0; py < OverlaySize; py++)
        {
            var dy = (py + 0.5d) - center;
            for (var px = 0; px < OverlaySize; px++)
            {
                var dx = (px + 0.5d) - center;
                var distance = Math.Sqrt((dx * dx) + (dy * dy));
                var index = ((py * OverlaySize) + px) * 4;

                var ringDistance = Math.Abs(distance - radius);
                var band = InverseSmoothStep(thickness - 0.7d, thickness + 1.1d, ringDistance);
                var halo = Math.Exp(
                    -(ringDistance * ringDistance) / (2d * haloWidth * haloWidth)) *
                    haloStrength;
                var ringAlpha = Math.Max(band, halo) * fade;

                var dot = InverseSmoothStep(dotRadius - 0.6d, dotRadius + 1.0d, distance) *
                          dotFade;

                var total = Math.Clamp(ringAlpha + dot, 0d, 1d);
                if (total <= 0.001d)
                {
                    _pixels[index] = 0;
                    _pixels[index + 1] = 0;
                    _pixels[index + 2] = 0;
                    _pixels[index + 3] = 0;
                    continue;
                }

                var weight = ringAlpha + dot;
                var red = ((AccentR * ringAlpha) + (DotR * dot)) / weight;
                var green = ((AccentG * ringAlpha) + (DotG * dot)) / weight;
                var blue = ((AccentB * ringAlpha) + (DotB * dot)) / weight;

                // Pre-multiplied BGRA for UpdateLayeredWindow(ULW_ALPHA).
                _pixels[index] = (byte)Math.Round(Math.Clamp(blue * total, 0d, 255d));
                _pixels[index + 1] = (byte)Math.Round(Math.Clamp(green * total, 0d, 255d));
                _pixels[index + 2] = (byte)Math.Round(Math.Clamp(red * total, 0d, 255d));
                _pixels[index + 3] = (byte)Math.Round(Math.Clamp(total * 255d, 0d, 255d));
            }
        }
    }

    private static double InverseSmoothStep(double edge0, double edge1, double value)
    {
        if (edge1 <= edge0)
        {
            return value <= edge0 ? 1d : 0d;
        }

        var t = Math.Clamp((value - edge0) / (edge1 - edge0), 0d, 1d);
        return 1d - (t * t * (3d - (2d * t)));
    }

    private void UpdateWindow(OverlayResources resources, int x, int y)
    {
        Marshal.Copy(_pixels, 0, resources.Bits, _pixels.Length);
        GdiFlush();

        var destination = new POINT
        {
            X = x - (OverlaySize / 2),
            Y = y - (OverlaySize / 2)
        };
        var source = new POINT();
        var size = new SIZE
        {
            Cx = OverlaySize,
            Cy = OverlaySize
        };
        var blend = new BLENDFUNCTION
        {
            BlendOp = AcSrcOver,
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = AcSrcAlpha
        };

        var updated = UpdateLayeredWindow(
            resources.Hwnd,
            IntPtr.Zero,
            ref destination,
            ref size,
            resources.MemoryDc,
            ref source,
            0,
            ref blend,
            UlwAlpha);

        if (updated && !resources.Shown)
        {
            ShowWindow(resources.Hwnd, SwShowNoActivate);
            resources.Shown = true;
        }
    }

    private static void HideWindow(OverlayResources resources)
    {
        if (resources.Shown)
        {
            ShowWindow(resources.Hwnd, SwHide);
            resources.Shown = false;
        }
    }

    private static OverlayResources? CreateResources()
    {
        if (!EnsureWindowClass())
        {
            return null;
        }

        var hInstance = GetModuleHandleW(null);
        var hwnd = CreateWindowExW(
            WsExLayered | WsExTransparent | WsExTopmost | WsExToolWindow | WsExNoActivate,
            WindowClassName,
            "SplashDown AI Cursor",
            WsPopup,
            0,
            0,
            OverlaySize,
            OverlaySize,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (!SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture))
            {
                Debug.WriteLine(
                    $"SplashDown overlay capture exclusion failed: {Marshal.GetLastWin32Error()}");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown overlay capture exclusion threw: {ex.GetType().Name}");
        }

        var screenDc = GetDC(IntPtr.Zero);
        var memoryDc = CreateCompatibleDC(screenDc);
        if (screenDc != IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }

        if (memoryDc == IntPtr.Zero)
        {
            DestroyWindow(hwnd);
            return null;
        }

        var bitmapInfo = new BITMAPINFO
        {
            BmiHeader = new BITMAPINFOHEADER
            {
                BiSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                BiWidth = OverlaySize,
                BiHeight = -OverlaySize,
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0,
                BiSizeImage = OverlaySize * OverlaySize * 4
            }
        };

        var dib = CreateDIBSection(
            memoryDc,
            ref bitmapInfo,
            0,
            out var bits,
            IntPtr.Zero,
            0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            DeleteDC(memoryDc);
            DestroyWindow(hwnd);
            return null;
        }

        var previous = SelectObject(memoryDc, dib);
        return new OverlayResources(hwnd, memoryDc, dib, previous, bits);
    }

    private static bool EnsureWindowClass()
    {
        lock (ClassGate)
        {
            if (_classRegistered)
            {
                return true;
            }

            var hInstance = GetModuleHandleW(null);
            var wndClass = new WNDCLASSEX
            {
                CbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                Style = 0,
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(WindowProc),
                CbClsExtra = 0,
                CbWndExtra = 0,
                HInstance = hInstance,
                HIcon = IntPtr.Zero,
                HCursor = IntPtr.Zero,
                HbrBackground = IntPtr.Zero,
                LpszMenuName = null,
                LpszClassName = WindowClassName
            };

            var atom = RegisterClassExW(ref wndClass);
            if (atom == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorClassAlreadyExists)
                {
                    return false;
                }
            }

            _classRegistered = true;
            return true;
        }
    }

    private static IntPtr StaticWindowProc(
        IntPtr hwnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam)
    {
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private enum EffectMode
    {
        None,
        Ripple,
        Drag
    }

    private sealed class OverlayResources : IDisposable
    {
        private bool _disposed;

        public OverlayResources(
            IntPtr hwnd,
            IntPtr memoryDc,
            IntPtr dib,
            IntPtr previousObject,
            IntPtr bits)
        {
            Hwnd = hwnd;
            MemoryDc = memoryDc;
            Dib = dib;
            PreviousObject = previousObject;
            Bits = bits;
        }

        public IntPtr Hwnd { get; }

        public IntPtr MemoryDc { get; }

        public IntPtr Dib { get; }

        public IntPtr PreviousObject { get; }

        public IntPtr Bits { get; }

        public bool Shown { get; set; }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (PreviousObject != IntPtr.Zero)
            {
                SelectObject(MemoryDc, PreviousObject);
            }

            if (Dib != IntPtr.Zero)
            {
                DeleteObject(Dib);
            }

            if (MemoryDc != IntPtr.Zero)
            {
                DeleteDC(MemoryDc);
            }

            if (Hwnd != IntPtr.Zero)
            {
                DestroyWindow(Hwnd);
            }
        }
    }

    private const string WindowClassName = "SplashDownAiCursorOverlay";

    private delegate IntPtr WndProcDelegate(
        IntPtr hwnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint CbSize;
        public uint Style;
        public IntPtr LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr HInstance;
        public IntPtr HIcon;
        public IntPtr HCursor;
        public IntPtr HbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? LpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string LpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int Cx;
        public int Cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER BmiHeader;
        public uint BmiColors;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX wndClass);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr parameter);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(
        IntPtr hwnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref POINT pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint flags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO bitmapInfo,
        uint usage,
        out IntPtr bits,
        IntPtr section,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();
}
