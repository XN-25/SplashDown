using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace SplashDown.App;

public sealed partial class HudWindow : Window
{
    private const int BaseWidth = 380;
    private const int BaseHeight = 46;
    private const int ExpandedWidth = 380;
    private const int ExpandedHeight = 220;
    private const int BaseMargin = 12;
    private const double BaseDpi = 96.0;

    private const int GwlWndProc = -4;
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

    private const uint WmActivate = 0x0006;
    private const uint WmKeyDown = 0x0100;
    private const uint WmHotkey = 0x0312;
    private const int WaInactive = 0;
    private const int VkEscape = 0x1B;
    private const int HotkeyId = 0x5344;

    private readonly IntPtr _hwnd;
    private readonly HotkeySettings _hotkeySettings;
    private readonly WndProcDelegate _wndProcDelegate;
    private IntPtr _originalWndProc;
    private bool _hotkeyRegistered;
    private bool _isWorking;

    public HudState State { get; private set; } = HudState.Collapsed;
    public string ConfirmationDescription { get; private set; } = string.Empty;
    public bool IsWorking => _isWorking;

    public event Action<string>? PromptSubmitted;
    public event Action? StopRequested;
    public event Action<bool>? ConfirmationDecided;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public HudWindow()
    {
        InitializeComponent();
        SystemBackdrop = null;

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _hotkeySettings = new HotkeySettings();
        _wndProcDelegate = HudWndProc;

        ConfigureWindow();
        ApplyDwmAttributes(_hwnd);
        ApplyStylesForState(State);
        SubclassWindowProc();
        RegisterGlobalHotkey();
        PositionWindow(_hwnd);
        SetStatus("Ready", Color.FromArgb(255, 46, 204, 113));

        Closed += OnWindowClosed;
    }

    public void SetStatus(string text, Color color)
    {
        StatusTextBlock.Text = text;
        StatusEllipse.Fill = new SolidColorBrush(color);
    }

    public void ShowWithoutActivation()
    {
        SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpShowWindow);
        UpdateWindow(_hwnd);
    }

    public void Collapse()
    {
        TransitionTo(HudState.Collapsed);
    }

    public void ExpandToInput()
    {
        TransitionTo(HudState.ExpandedInput);
        FocusWindow();
        FocusActiveInputControl();
    }

    public void ShowConfirmation(string description)
    {
        ConfirmationDescription = description ?? string.Empty;
        ConfirmationDescriptionText.Text = ConfirmationDescription;
        TransitionTo(HudState.ExpandedConfirm);
        FocusWindow();
    }

    public void SetWorking(bool working)
    {
        _isWorking = working;
        SendStopButton.Content = working ? "Stop" : "Send";

        if (working && State == HudState.ExpandedInput)
        {
            SendStopButton.Focus(FocusState.Programmatic);
        }
    }

    private void TransitionTo(HudState state)
    {
        State = state;
        InputPanel.Visibility = state == HudState.ExpandedInput
            ? Visibility.Visible
            : Visibility.Collapsed;
        ConfirmationPanel.Visibility = state == HudState.ExpandedConfirm
            ? Visibility.Visible
            : Visibility.Collapsed;

        ApplyStylesForState(state);
        PositionWindow(_hwnd);
    }

    private void FocusActiveInputControl()
    {
        if (State != HudState.ExpandedInput)
        {
            return;
        }

        if (_isWorking)
        {
            SendStopButton.Focus(FocusState.Programmatic);
        }
        else
        {
            PromptTextBox.Focus(FocusState.Programmatic);
        }
    }

    private void PromptTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && !IsShiftDown())
        {
            e.Handled = true;
            SubmitPrompt();
        }
    }

    private static bool IsShiftDown()
    {
        var state = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        return (state & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
    }

    private void SendStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isWorking)
        {
            StopRequested?.Invoke();
        }
        else
        {
            SubmitPrompt();
        }
    }

    private void SubmitPrompt()
    {
        var prompt = PromptTextBox.Text.Trim();
        if (prompt.Length == 0)
        {
            return;
        }

        PromptTextBox.Text = string.Empty;
        PromptSubmitted?.Invoke(prompt);
        Collapse();
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        ResolveConfirmation(true);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        ResolveConfirmation(false);
    }

    private void ResolveConfirmation(bool confirmed)
    {
        ConfirmationDecided?.Invoke(confirmed);
        Collapse();
    }

    private void ApplyStylesForState(HudState state)
    {
        var extendedStyle = GetWindowLongPtr(_hwnd, GwlExStyle).ToInt64();
        extendedStyle |= WsExToolWindow;

        if (state == HudState.Collapsed)
        {
            extendedStyle |= WsExNoActivate;
        }
        else
        {
            extendedStyle &= ~WsExNoActivate;
        }

        SetWindowLongPtr(_hwnd, GwlExStyle, new IntPtr(extendedStyle));
    }

    private void FocusWindow()
    {
        Activate();
        _ = SetForegroundWindow(_hwnd);
        _ = SetFocus(_hwnd);
    }

    private void ToggleExpandedInput()
    {
        if (State == HudState.Collapsed)
        {
            ExpandToInput();
        }
        else
        {
            Collapse();
        }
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

    private static void ApplyDwmAttributes(IntPtr hwnd)
    {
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

    private void SubclassWindowProc()
    {
        var newWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
        _originalWndProc = SetWindowLongPtr(_hwnd, GwlWndProc, newWndProc);
    }

    private void RegisterGlobalHotkey()
    {
        _hotkeyRegistered = RegisterHotKey(
            _hwnd,
            HotkeyId,
            (uint)_hotkeySettings.Modifiers,
            _hotkeySettings.VirtualKey);

        if (!_hotkeyRegistered)
        {
            Debug.WriteLine(
                $"SplashDown failed to register the global hotkey (Win32 error {Marshal.GetLastWin32Error()}).");
        }
    }

    private void PositionWindow(IntPtr hwnd)
    {
        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / BaseDpi : 1.0;

        var logicalWidth = State == HudState.Collapsed ? BaseWidth : ExpandedWidth;
        var logicalHeight = State == HudState.Collapsed ? BaseHeight : ExpandedHeight;
        var width = Math.Min((int)Math.Round(logicalWidth * scale), workArea.Width);
        var height = Math.Min((int)Math.Round(logicalHeight * scale), workArea.Height);
        var margin = (int)Math.Round(BaseMargin * scale);

        var x = workArea.X + margin;
        var y = workArea.Y + workArea.Height - height - margin;

        x = Math.Clamp(x, workArea.X, workArea.X + workArea.Width - width);
        y = Math.Clamp(y, workArea.Y, workArea.Y + workArea.Height - height);

        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    private IntPtr HudWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmHotkey && wParam.ToInt64() == HotkeyId)
        {
            ToggleExpandedInput();
            return IntPtr.Zero;
        }

        if (msg == WmKeyDown && wParam.ToInt32() == VkEscape && State != HudState.Collapsed)
        {
            Collapse();
            return IntPtr.Zero;
        }

        var result = CallWindowProc(_originalWndProc, hWnd, msg, wParam, lParam);

        if (msg == WmActivate &&
            (wParam.ToInt64() & 0xFFFF) == WaInactive &&
            State != HudState.Collapsed)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (State != HudState.Collapsed)
                {
                    Collapse();
                }
            });
        }

        return result;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_hotkeyRegistered)
        {
            _ = UnregisterHotKey(_hwnd, HotkeyId);
            _hotkeyRegistered = false;
        }

        if (_originalWndProc != IntPtr.Zero)
        {
            _ = SetWindowLongPtr(_hwnd, GwlWndProc, _originalWndProc);
            _originalWndProc = IntPtr.Zero;
        }

        Closed -= OnWindowClosed;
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

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(
        IntPtr lpPrevWndFunc,
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam);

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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);
}
