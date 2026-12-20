using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace SplashDown.App;

public sealed partial class HudWindow : Window
{
    private const int BaseWidth = 380;
    private const int BaseHeight = 46;
    private const int BaseMargin = 12;
    private const double BaseDpi = 96.0;

    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;

    private const int DwmwaNcRenderingPolicy = 2;
    private const int DwmNcrpDisabled = 1;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmWindowCornerDoNotRound = 1;
    private const int DwmwaBorderColor = 34;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    public HudWindow()
    {
        InitializeComponent();
        SystemBackdrop = null;

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ConfigureWindow();
        ConfigureHudWindow(hwnd);
        PositionWindow(hwnd);
        SetStatus("Ready", Color.FromArgb(255, 46, 204, 113));
    }

    public void SetStatus(string text, Color color)
    {
        StatusTextBlock.Text = text;
        StatusEllipse.Fill = new SolidColorBrush(color);
    }

    public void ShowWithoutActivation()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        SetWindowPos(
            hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpShowWindow);
        UpdateWindow(hwnd);
    }

    private void ConfigureWindow()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
    }

    private static void ConfigureHudWindow(IntPtr hwnd)
    {
        var extendedStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        extendedStyle |= WsExToolWindow | WsExNoActivate;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(extendedStyle));

        var ncRenderingPolicy = DwmNcrpDisabled;
        _ = DwmSetWindowAttribute(
            hwnd,
            DwmwaNcRenderingPolicy,
            ref ncRenderingPolicy,
            sizeof(int));

        var cornerPreference = DwmWindowCornerDoNotRound;
        _ = DwmSetWindowAttribute(
            hwnd,
            DwmwaWindowCornerPreference,
            ref cornerPreference,
            sizeof(int));

        var borderColor = DwmColorNone;
        _ = DwmSetWindowAttribute(
            hwnd,
            DwmwaBorderColor,
            ref borderColor,
            sizeof(int));
    }

    private void PositionWindow(IntPtr hwnd)
    {
        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / BaseDpi : 1.0;

        var hudWidth = (int)Math.Round(BaseWidth * scale);
        var hudHeight = (int)Math.Round(BaseHeight * scale);
        var margin = (int)Math.Round(BaseMargin * scale);
        var x = workArea.X + margin;
        var y = workArea.Y + workArea.Height - hudHeight - margin;

        AppWindow.MoveAndResize(new RectInt32(x, y, hudWidth, hudHeight));
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
    {
        return IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));
    }

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        return IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
            : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
