using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SplashDown.App;

/// <summary>
/// Click-through visual cursor feedback for synthesized pointer actions.
/// Renders a layered popup window on its own background thread using pure
/// Win32 APIs (no OS cursor changes and no extra packages). The overlay is
/// hidden around SplashDown screenshots via <see cref="SuppressForCapture"/>
/// instead of WDA_EXCLUDEFROMCAPTURE, which can make layered windows invisible
/// on some Windows 11/DWM driver combinations.
/// </summary>
public sealed class AiCursorOverlay : IDisposable
{
    private const int OverlaySize = 88;
    private const int RippleDurationMs = 550;
    private const int DragHoldMs = 480;
    private const int DragFadeMs = 260;
    private const int FrameIntervalMs = 16;
    private const int SuppressAckTimeoutMs = 100;

    private const uint WsPopup = 0x80000000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoActivate = 0x08000000;

    private const uint PmRemove = 0x0001;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private const int SwHide = 0;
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

    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly AutoResetEvent _suppressAck = new(false);
    private readonly byte[] _pixels = new byte[OverlaySize * OverlaySize * 4];
    private readonly bool _enableNativeWindow;
    private readonly Action<string>? _diagLog;

    private Thread? _thread;
    private bool _disposed;
    private bool _updateFailureLogged;
    private EffectMode _mode = EffectMode.None;
    private int _x;
    private int _y;
    private int _suppressCount;
    private long _effectStartMs;
    private long _lastDragUpdateMs;

    public AiCursorOverlay()
        : this(enableNativeWindow: true, diagLog: null)
    {
    }

    internal AiCursorOverlay(bool enableNativeWindow, Action<string>? diagLog = null)
    {
        _enableNativeWindow = enableNativeWindow;
        _diagLog = diagLog;
    }

    internal static int WndClassExStructSize => Marshal.SizeOf<WNDCLASSEX>();

    internal int SuppressionDepth
    {
        get
        {
            lock (_gate)
            {
                return _suppressCount;
            }
        }
    }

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

    /// <summary>
    /// Ref-counted capture suppression: hides the overlay window immediately
    /// for the duration of the returned scope and restores it afterwards.
    /// Safe and effectively a no-op when no ripple is active.
    /// </summary>
    public IDisposable SuppressForCapture()
    {
        var waitForHide = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return NoOpDisposable.Instance;
            }

            if (_suppressCount == 0)
            {
                try
                {
                    _suppressAck.Reset();
                }
                catch (ObjectDisposedException)
                {
                    // Shutting down; suppression is a no-op.
                }
            }

            _suppressCount++;
            waitForHide =
                _enableNativeWindow &&
                _mode != EffectMode.None &&
                _thread is { IsAlive: true };
        }

        Signal();

        if (waitForHide)
        {
            try
            {
                _suppressAck.WaitOne(SuppressAckTimeoutMs);
            }
            catch (ObjectDisposedException)
            {
                // Shutting down; suppression is best-effort.
            }
        }

        return new SuppressToken(this);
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
            DisposeEvent(_wake);
            DisposeEvent(_suppressAck);
        }
    }

    private void ReleaseSuppression()
    {
        var signal = false;
        lock (_gate)
        {
            if (_disposed || _suppressCount == 0)
            {
                return;
            }

            _suppressCount--;
            signal = _suppressCount == 0;
        }

        if (signal)
        {
            Signal();
        }
    }

    private static void DisposeEvent(EventWaitHandle handle)
    {
        try
        {
            handle.Dispose();
        }
        catch
        {
            // Already disposed.
        }
    }

    private void EnsureThreadLocked()
    {
        if (!_enableNativeWindow)
        {
            return;
        }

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

    private void Log(string message)
    {
        try
        {
            _diagLog?.Invoke(message);
        }
        catch
        {
            // Diagnostics must never break overlay rendering.
        }
    }

    private void LogUpdateFailureOnce()
    {
        if (_updateFailureLogged)
        {
            return;
        }

        _updateFailureLogged = true;
        Log($"UpdateLayeredWindow failed err={Marshal.GetLastWin32Error()}");
    }

    private void RunLoop()
    {
        OverlayResources? resources = null;
        try
        {
            PumpMessages();
            resources = CreateResources();
            if (resources is null)
            {
                return;
            }

            while (true)
            {
                PumpMessages();

                EffectMode mode;
                int x;
                int y;
                int suppressCount;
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
                    suppressCount = _suppressCount;
                    startMs = _effectStartMs;
                    lastDragMs = _lastDragUpdateMs;
                }

                if (suppressCount > 0)
                {
                    HideWindow(resources);
                    SignalSuppressAck();
                    PumpMessages();
                    _wake.WaitOne(FrameIntervalMs);
                    continue;
                }

                if (mode == EffectMode.None)
                {
                    HideWindow(resources);
                    PumpMessages();
                    _wake.WaitOne(50);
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

                PumpMessages();
                _wake.WaitOne(FrameIntervalMs);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown overlay loop failed: {ex.GetType().Name}");
            Log($"loop failed {ex.GetType().Name}: {ex.Message}");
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
        var radius = 6d + (32d * ease);
        var thickness = 4.6d - (1.8d * t);
        var fade = (1d - (t * t)) * 0.98d;
        var dotRadius = 5.0d * (1d - (0.25d * t));
        var dotFade = 1d - (0.55d * t);

        RenderFrame(radius, thickness, fade, dotRadius, dotFade, glowScale: 1.25d);
    }

    private void RenderDrag(double opacity)
    {
        if (opacity <= 0d)
        {
            Array.Clear(_pixels, 0, _pixels.Length);
            return;
        }

        RenderFrame(
            radius: 26d,
            thickness: 3.8d,
            fade: opacity * 0.95d,
            dotRadius: 4.5d,
            dotFade: opacity,
            glowScale: 1.0d);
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
        var haloWidth = 2.8d;
        var haloStrength = 0.55d * glowScale;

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

        if (!updated)
        {
            LogUpdateFailureOnce();
            return;
        }

        _updateFailureLogged = false;

        // Re-assert topmost z-order and show without activation every frame so
        // newly focused target apps never cover the ripple.
        SetWindowPos(
            resources.Hwnd,
            HwndTopmost,
            destination.X,
            destination.Y,
            OverlaySize,
            OverlaySize,
            SwpNoActivate | SwpShowWindow | SwpNoMove | SwpNoSize);
        resources.Shown = true;

        bool suppressed;
        lock (_gate)
        {
            suppressed = _suppressCount > 0 || _disposed;
        }

        if (suppressed)
        {
            HideWindow(resources);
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

    private void SignalSuppressAck()
    {
        try
        {
            _suppressAck.Set();
        }
        catch (ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    private static void PumpMessages()
    {
        while (PeekMessageW(out var message, IntPtr.Zero, 0, 0, PmRemove))
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
    }

    private OverlayResources? CreateResources()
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
            var error = Marshal.GetLastWin32Error();
            Log($"CreateWindowExW failed err={error}");
            return null;
        }

        var screenDc = GetDC(IntPtr.Zero);
        var memoryDc = CreateCompatibleDC(screenDc);
        if (screenDc != IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }

        if (memoryDc == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            Log($"CreateCompatibleDC failed err={error}");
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
            var error = Marshal.GetLastWin32Error();
            Log($"CreateDIBSection failed err={error}");
            DeleteDC(memoryDc);
            DestroyWindow(hwnd);
            return null;
        }

        var previous = SelectObject(memoryDc, dib);
        _updateFailureLogged = false;
        Log($"created hwnd=0x{hwnd.ToInt64():X} size={OverlaySize}");
        return new OverlayResources(hwnd, memoryDc, dib, previous, bits);
    }

    private bool EnsureWindowClass()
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
                CbSize = (uint)WndClassExStructSize,
                Style = 0,
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(WindowProc),
                CbClsExtra = 0,
                CbWndExtra = 0,
                HInstance = hInstance,
                HIcon = IntPtr.Zero,
                HCursor = IntPtr.Zero,
                HbrBackground = IntPtr.Zero,
                LpszMenuName = null,
                LpszClassName = WindowClassName,
                HIconSm = IntPtr.Zero
            };

            var atom = RegisterClassExW(ref wndClass);
            if (atom == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorClassAlreadyExists)
                {
                    Log(
                        $"RegisterClassExW failed err={error} cbSize={WndClassExStructSize}");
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

    private sealed class SuppressToken : IDisposable
    {
        private AiCursorOverlay? _owner;

        public SuppressToken(AiCursorOverlay owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseSuppression();
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public POINT Point;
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
        public IntPtr HIconSm;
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
    private static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr hwndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(
        out MSG message,
        IntPtr hwnd,
        uint filterMin,
        uint filterMax,
        uint remove);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG message);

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
