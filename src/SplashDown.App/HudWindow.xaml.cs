using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using WinRT;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace SplashDown.App;

public sealed partial class HudWindow : Window, INotifyPropertyChanged
{
    private const int MaxCardWidth = 380;
    private const int CollapsedMinWidth = 220;
    private const int BaseMargin = 12;
    private const double GlowPadding = 24;
    private const float GlowBlurRadius = 18f;
    private const double GlowPulseSeconds = 3.5;
    private const double BaseDpi = 96.0;

    private const int GwlWndProc = -4;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const long WsCaption = 0x00C00000L;
    private const long WsBorder = 0x00800000L;
    private const long WsDlgFrame = 0x00400000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsExWindowEdge = 0x00000100L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;

    private const int DwmwaNcRenderingPolicy = 2;
    private const int DwmNcrpDisabled = 2; // DWMNCRP_DISABLED (0 = window style, 1 = enabled)
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmWindowCornerDoNotRound = 1;
    private const int DwmwaBorderColor = 34;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    private const uint WmEraseBackground = 0x0014;
    private const uint WmKeyDown = 0x0100;
    private const uint WmHotkey = 0x0312;
    private const int VkEscape = 0x1B;
    private const int HotkeyId = 0x5344;
    private const int GclpHbrBackground = -10;
    private const int NullBrush = 5;

    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint WineventOutOfContext = 0x0000;
    private const int SwShowNoActivate = 4;
    private const int SwRestore = 9;
    private static readonly IntPtr HwndTopmost = new IntPtr(-1);

    private readonly IntPtr _hwnd;
    private readonly HotkeySettings _hotkeySettings;
    private readonly ToolTip _hotkeyToolTip;
    private readonly WndProcDelegate _wndProcDelegate;
    private readonly WinEventDelegate _winEventDelegate;
    private IntPtr _originalWndProc;
    private IntPtr _foregroundHook;
    private IntPtr _minimizeEndHook;
    private XamlRoot? _xamlRoot;
    private Windows.UI.Composition.Compositor? _compositor;
    private Windows.UI.Composition.CompositionBrush? _transparentWindowBrush;
    private Microsoft.UI.Composition.Compositor? _glowCompositor;
    private Microsoft.UI.Composition.SpriteVisual? _glowVisual;
    private Microsoft.UI.Composition.DropShadow? _glowShadow;
    private static IntPtr _dispatcherQueueController = IntPtr.Zero;
    private bool _hotkeyRegistered;
    private bool _isWorking;
    private bool _isShown;
    private string _statusText = "Ready";
    private string _titleText = "SplashDown";
    private Color _statusColor = HudStatusColors.Ready;
    private Color _effectiveStatusColor = HudStatusColors.Ready;
    private double _progressPercent;

    public HudState State { get; private set; } = HudState.Collapsed;
    public string ConfirmationDescription { get; private set; } = string.Empty;
    public bool IsWorking => _isWorking;

    public double ProgressPercent
    {
        get => _progressPercent;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 100.0);
            if (Math.Abs(_progressPercent - clamped) < 0.001)
            {
                return;
            }

            _progressPercent = clamped;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProgressPercent)));
            if (TaskProgressBar is not null && Math.Abs(TaskProgressBar.Value - _progressPercent) > 0.001)
            {
                TaskProgressBar.Value = _progressPercent;
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? PromptSubmitted;
    public event Action? StopRequested;
    public event Action? SettingsRequested;
    public event Action<bool>? ConfirmationDecided;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    public HudWindow()
    {
        InitializeComponent();
        SystemBackdrop = null;
        ExtendsContentIntoTitleBar = true;

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _hotkeySettings = new HotkeySettings();
        _wndProcDelegate = HudWndProc;
        _winEventDelegate = OnWinEvent;

        ConfigureWindow();
        ApplyDwmAttributes(_hwnd);
        ApplyStylesForState(State);
        RefreshNonClientFrame();
        RemoveWindowBackgroundBrush();
        SubclassWindowProc();
        RegisterGlobalHotkey();
        InstallWinEventHooks();

        _hotkeyToolTip = new ToolTip
        {
            Content = $"SplashDown \u2014 {_hotkeySettings.DisplayText}",
            Placement = PlacementMode.Top,
        };
        ToolTipService.SetToolTip(PillBorder, _hotkeyToolTip);
        PillBorder.PointerEntered += PillBorder_PointerEntered;
        PillBorder.PointerExited += PillBorder_PointerExited;
        FooterHintText.Text = $"Esc close \u00b7 {_hotkeySettings.DisplayText} toggle";

        RootGrid.Loaded += OnRootGridLoaded;
        RootGrid.ActualThemeChanged += OnRootGridActualThemeChanged;
        PillBorder.SizeChanged += OnPillBorderSizeChanged;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        SetTitle("SplashDown");
        SetStatus("Ready", HudStatusColors.Ready);
        UpdateActionLabels();
        ApplyStateVisuals(State);
        PositionWindow(_hwnd);
    }

    public void SetTitle(string title)
    {
        _titleText = title ?? string.Empty;
        TitleTextBlock.Text = _titleText;
    }

    public void SetStatus(string text, Color color)
    {
        _statusText = text ?? string.Empty;
        _statusColor = color;
        _effectiveStatusColor = color;
        StatusTextBlock.Text = _statusText;
        CollapsedTextBlock.Text = _statusText;
        ApplyStatusBrush(_effectiveStatusColor);

        if (_isShown && State == HudState.Collapsed)
        {
            PositionWindow(_hwnd);
        }
    }

    public void SetProgress(double percent)
    {
        ProgressPercent = percent;
    }

    public void SetWorking(bool working)
    {
        _isWorking = working;
        UpdateActionLabels();
        _effectiveStatusColor = working ? HudStatusColors.Working : _statusColor;
        ApplyStatusBrush(_effectiveStatusColor);

        // The determinate bar is active in the input/working card; confirmation hides it.
        if (State == HudState.ExpandedInput)
        {
            TaskProgressBar.Visibility = Visibility.Visible;
        }

        if (State == HudState.ExpandedInput && working)
        {
            PrimaryButton.Focus(FocusState.Programmatic);
        }
    }

    private void ApplyStatusBrush(Color color)
    {
        var brush = ResolveStatusBrush(color);
        if (brush is not null)
        {
            StatusTextBlock.Foreground = brush;
        }
    }

    private SolidColorBrush? ResolveStatusBrush(Color color)
    {
        Border probe;
        if (color.Equals(HudStatusColors.Working))
        {
            probe = WorkingBrushProbe;
        }
        else if (color.Equals(HudStatusColors.Error))
        {
            probe = ErrorBrushProbe;
        }
        else if (color.Equals(HudStatusColors.Info))
        {
            probe = InfoBrushProbe;
        }
        else
        {
            probe = ReadyBrushProbe;
        }

        return probe.Background as SolidColorBrush;
    }

    public void ShowWithoutActivation()
    {
        _isShown = true;
        SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpShowWindow);
        UpdateWindow(_hwnd);
        PositionWindow(_hwnd);
    }

    public void Collapse()
    {
        if (State == HudState.Collapsed)
        {
            return;
        }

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
        FocusActiveInputControl();
    }

    private void UpdateActionLabels()
    {
        if (State == HudState.ExpandedConfirm)
        {
            PrimaryButton.Content = "Confirm";
            SecondaryButton.Content = "Cancel";
        }
        else
        {
            PrimaryButton.Content = _isWorking ? "Stop" : "Send";
            SecondaryButton.Content = "Settings";
        }
    }

    private void TransitionTo(HudState state)
    {
        State = state;
        if (state != HudState.Collapsed)
        {
            _hotkeyToolTip.IsOpen = false;
        }

        ApplyStateVisuals(state);
        UpdateActionLabels();
        ApplyStylesForState(state);
        PositionWindow(_hwnd);
    }

    private void ApplyStateVisuals(HudState state)
    {
        var collapsed = state == HudState.Collapsed;
        CollapsedContent.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        ExpandedContent.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        InputPanel.Visibility = state == HudState.ExpandedInput
            ? Visibility.Visible
            : Visibility.Collapsed;
        ConfirmationPanel.Visibility = state == HudState.ExpandedConfirm
            ? Visibility.Visible
            : Visibility.Collapsed;
        TaskProgressBar.Visibility = state == HudState.ExpandedInput
            ? Visibility.Visible
            : Visibility.Collapsed;
        ButtonsRow.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        FooterHintText.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;

        if (collapsed)
        {
            PillBorder.Padding = new Thickness(12, 8, 16, 8);
            PillBorder.CornerRadius = new CornerRadius(29);
            PillBorder.MinWidth = CollapsedMinWidth;
            PillBorder.MaxWidth = MaxCardWidth;
            PillBorder.Width = double.NaN;
        }
        else
        {
            PillBorder.Padding = new Thickness(18, 16, 18, 16);
            PillBorder.CornerRadius = new CornerRadius(22);
            PillBorder.MinWidth = 0;
            PillBorder.MaxWidth = MaxCardWidth;
            PillBorder.Width = MaxCardWidth;
        }
    }

    private void FocusActiveInputControl()
    {
        if (State == HudState.ExpandedConfirm)
        {
            PrimaryButton.Focus(FocusState.Programmatic);
            return;
        }

        if (State != HudState.ExpandedInput)
        {
            return;
        }

        if (_isWorking)
        {
            PrimaryButton.Focus(FocusState.Programmatic);
        }
        else
        {
            PromptTextBox.Focus(FocusState.Programmatic);
        }
    }

    private void PillBorder_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (State == HudState.Collapsed)
        {
            e.Handled = true;
            ExpandToInput();
        }
    }

    private void PillBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (State == HudState.Collapsed)
        {
            _hotkeyToolTip.IsOpen = true;
        }
    }

    private void PillBorder_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hotkeyToolTip.IsOpen = false;
    }

    private void PromptTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && !IsShiftDown())
        {
            e.Handled = true;
            SubmitPrompt();
        }
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && State != HudState.Collapsed)
        {
            e.Handled = true;
            Collapse();
        }
    }

    private static bool IsShiftDown()
    {
        var state = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        return (state & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
    }

    private void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (State == HudState.ExpandedConfirm)
        {
            ResolveConfirmation(true);
            return;
        }

        if (State != HudState.ExpandedInput)
        {
            return;
        }

        if (_isWorking)
        {
            StopRequested?.Invoke();
        }
        else
        {
            SubmitPrompt();
        }
    }

    private void SecondaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (State == HudState.ExpandedConfirm)
        {
            ResolveConfirmation(false);
            return;
        }

        if (State == HudState.ExpandedInput)
        {
            SettingsRequested?.Invoke();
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
        try
        {
            PromptSubmitted?.Invoke(prompt);
        }
        finally
        {
            Collapse();
        }
    }

    private void ResolveConfirmation(bool confirmed)
    {
        try
        {
            ConfirmationDecided?.Invoke(confirmed);
        }
        finally
        {
            Collapse();
        }
    }

    private void ApplyStylesForState(HudState state)
    {
        var extendedStyle = GetWindowLongPtr(_hwnd, GwlExStyle).ToInt64();
        extendedStyle |= WsExToolWindow;
        extendedStyle &= ~WsExWindowEdge;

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

    private void OnWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated &&
            State != HudState.Collapsed)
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

    private void RefreshNonClientFrame()
    {
        var style = GetWindowLongPtr(_hwnd, GwlStyle).ToInt64();
        style &= ~(WsCaption | WsBorder | WsDlgFrame | WsThickFrame);
        SetWindowLongPtr(_hwnd, GwlStyle, new IntPtr(style));

        _ = SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    private void RemoveWindowBackgroundBrush()
    {
        _ = SetClassLongPtr(_hwnd, GclpHbrBackground, GetStockObject(NullBrush));
    }

    private static void EnsureWindowsDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null ||
            _dispatcherQueueController != IntPtr.Zero)
        {
            return;
        }

        var options = new DispatcherQueueOptions
        {
            Size = Marshal.SizeOf<DispatcherQueueOptions>(),
            ThreadType = 2,
            ApartmentType = 2,
        };
        _ = CreateDispatcherQueueController(options, out _dispatcherQueueController);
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

    private void InstallWinEventHooks()
    {
        _foregroundHook = SetWinEventHook(
            EventSystemForeground,
            EventSystemForeground,
            IntPtr.Zero,
            _winEventDelegate,
            0,
            0,
            WineventOutOfContext);

        _minimizeEndHook = SetWinEventHook(
            EventSystemMinimizeEnd,
            EventSystemMinimizeEnd,
            IntPtr.Zero,
            _winEventDelegate,
            0,
            0,
            WineventOutOfContext);

        if (_foregroundHook == IntPtr.Zero || _minimizeEndHook == IntPtr.Zero)
        {
            Debug.WriteLine(
                $"SplashDown failed to install WinEvent hooks (Win32 error {Marshal.GetLastWin32Error()}).");
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (!_isShown || (eventType != EventSystemForeground && eventType != EventSystemMinimizeEnd))
        {
            return;
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            ReassertTopMost();
        }
        else
        {
            DispatcherQueue.TryEnqueue(ReassertTopMost);
        }
    }

    private void ReassertTopMost()
    {
        if (!_isShown || !IsWindow(_hwnd))
        {
            return;
        }

        if (IsIconic(_hwnd))
        {
            _ = ShowWindow(_hwnd, SwRestore);
        }

        _ = SetWindowPos(
            _hwnd,
            HwndTopmost,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);

        _ = ShowWindow(_hwnd, SwShowNoActivate);
    }

    private void OnRootGridLoaded(object sender, RoutedEventArgs e)
    {
        if (_xamlRoot is null && RootGrid.XamlRoot is { } xamlRoot)
        {
            _xamlRoot = xamlRoot;
            _xamlRoot.Changed += OnXamlRootChanged;

            // Window.SystemBackdrop stays null; this transparent composition brush removes
            // the WinUI island's opaque black background so the rounded Border shows through.
            EnsureWindowsDispatcherQueue();
            _compositor = new Windows.UI.Composition.Compositor();
            _transparentWindowBrush = _compositor.CreateColorBrush(Color.FromArgb(0, 0, 0, 0));
            this.As<ICompositionSupportsSystemBackdrop>().SystemBackdrop = _transparentWindowBrush;

            InitializeGlow();
            RefreshThemeVisuals();
        }

        UpdateGlowSize();
        PositionWindow(_hwnd);
    }

    private void InitializeGlow()
    {
        if (_glowVisual is not null)
        {
            return;
        }

        _glowCompositor = ElementCompositionPreview.GetElementVisual(GlowHost).Compositor;
        _glowVisual = _glowCompositor.CreateSpriteVisual();
        _glowVisual.Brush = _glowCompositor.CreateColorBrush(Color.FromArgb(0, 0, 0, 0));

        _glowShadow = _glowCompositor.CreateDropShadow();
        _glowShadow.BlurRadius = GlowBlurRadius;
        _glowShadow.Offset = new System.Numerics.Vector3(0f, 0f, 0f);
        _glowShadow.SourcePolicy = CompositionDropShadowSourcePolicy.Default;
        _glowVisual.Shadow = _glowShadow;

        ElementCompositionPreview.SetElementChildVisual(GlowHost, _glowVisual);
        UpdateGlowSize();
    }

    private void UpdateGlowSize()
    {
        if (_glowVisual is null)
        {
            return;
        }

        var width = (float)PillBorder.ActualWidth;
        var height = (float)PillBorder.ActualHeight;
        if (width <= 0f || height <= 0f)
        {
            return;
        }

        _glowVisual.Size = new System.Numerics.Vector2(width, height);
    }

    private void UpdateGlowAppearance()
    {
        if (_glowShadow is null || _glowCompositor is null)
        {
            return;
        }

        if (GlowColorProbe.Background is not SolidColorBrush glowBrush)
        {
            return;
        }

        _glowShadow.Color = glowBrush.Color;
        _glowShadow.StopAnimation("Opacity");

        var dark = RootGrid.ActualTheme != ElementTheme.Light;
        var startOpacity = dark ? 0.16f : 0.12f;
        var endOpacity = dark ? 0.40f : 0.30f;

        var easing = CompositionEasingFunction.CreateSineEasingFunction(
            _glowCompositor,
            CompositionEasingFunctionMode.InOut);
        var animation = _glowCompositor.CreateScalarKeyFrameAnimation();
        animation.Duration = TimeSpan.FromSeconds(GlowPulseSeconds);
        animation.Direction = Microsoft.UI.Composition.AnimationDirection.Alternate;
        animation.IterationBehavior = AnimationIterationBehavior.Forever;
        animation.InsertKeyFrame(0.0f, startOpacity, easing);
        animation.InsertKeyFrame(1.0f, endOpacity, easing);

        _glowShadow.Opacity = startOpacity;
        _glowShadow.StartAnimation("Opacity", animation);
    }

    private void RefreshThemeVisuals()
    {
        ApplyStatusBrush(_effectiveStatusColor);
        UpdateGlowAppearance();
    }

    private void OnRootGridActualThemeChanged(FrameworkElement sender, object args)
    {
        RefreshThemeVisuals();
        DispatcherQueue.TryEnqueue(RefreshThemeVisuals);
    }

    private void OnPillBorderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateGlowSize();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        PositionWindow(_hwnd);
    }

    private double GetRasterizationScale(IntPtr hwnd)
    {
        var xamlRoot = RootGrid.XamlRoot;
        if (xamlRoot is not null && xamlRoot.RasterizationScale > 0)
        {
            return xamlRoot.RasterizationScale;
        }

        var dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / BaseDpi : 1.0;
    }

    private void PositionWindow(IntPtr hwnd)
    {
        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;
        var scale = GetRasterizationScale(hwnd);

        PillBorder.Measure(new Windows.Foundation.Size(MaxCardWidth, double.PositiveInfinity));
        var desired = PillBorder.DesiredSize;
        var logicalCardWidth = desired.Width > 0 ? desired.Width : MaxCardWidth;
        var logicalCardHeight = desired.Height > 0
            ? desired.Height
            : (State == HudState.Collapsed ? 48.0 : 250.0);
        var logicalWidth = logicalCardWidth + (GlowPadding * 2);
        var logicalHeight = logicalCardHeight + (GlowPadding * 2);

        var width = Math.Max(
            1,
            Math.Min((int)Math.Ceiling(logicalWidth * scale), workArea.Width));
        var height = Math.Max(
            1,
            Math.Min((int)Math.Ceiling(logicalHeight * scale), workArea.Height));
        var margin = (int)Math.Round(BaseMargin * scale);

        var clientX = workArea.X + margin;
        var clientY = workArea.Y + workArea.Height - height - margin;
        clientX = Math.Clamp(clientX, workArea.X, workArea.X + workArea.Width - width);
        clientY = Math.Clamp(clientY, workArea.Y, workArea.Y + workArea.Height - height);

        AppWindow.ResizeClient(new SizeInt32(width, height));

        var outerX = clientX;
        var outerY = clientY;
        if (GetWindowRect(hwnd, out var windowRect))
        {
            var clientOrigin = new NativePoint();
            if (ClientToScreen(hwnd, ref clientOrigin))
            {
                outerX -= clientOrigin.X - windowRect.Left;
                outerY -= clientOrigin.Y - windowRect.Top;
            }
        }

        AppWindow.Move(new PointInt32(outerX, outerY));
    }

    private IntPtr HudWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmEraseBackground)
        {
            return new IntPtr(1); // Prevent the Win32 background from painting over rounded corners.
        }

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

        return CallWindowProc(_originalWndProc, hWnd, msg, wParam, lParam);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _isShown = false;

        if (_foregroundHook != IntPtr.Zero)
        {
            _ = UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        if (_minimizeEndHook != IntPtr.Zero)
        {
            _ = UnhookWinEvent(_minimizeEndHook);
            _minimizeEndHook = IntPtr.Zero;
        }

        if (_xamlRoot is not null)
        {
            _xamlRoot.Changed -= OnXamlRootChanged;
            _xamlRoot = null;
        }

        RootGrid.Loaded -= OnRootGridLoaded;
        RootGrid.ActualThemeChanged -= OnRootGridActualThemeChanged;
        PillBorder.SizeChanged -= OnPillBorderSizeChanged;
        Activated -= OnWindowActivated;
        PillBorder.PointerEntered -= PillBorder_PointerEntered;
        PillBorder.PointerExited -= PillBorder_PointerExited;
        _hotkeyToolTip.IsOpen = false;

        if (_glowShadow is not null)
        {
            _glowShadow.StopAnimation("Opacity");
            _glowShadow = null;
        }

        _glowVisual = null;
        _glowCompositor = null;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int Size;
        public int ThreadType;
        public int ApartmentType;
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW", SetLastError = true)]
    private static extern IntPtr SetClassLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        out IntPtr dispatcherQueueController);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
}
