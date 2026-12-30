using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SplashDown.Cloud;
using SplashDown.Orchestration;
using WinRT;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace SplashDown.App;

public sealed partial class HudWindow : Window, INotifyPropertyChanged
{
    private const int MaxPillWidth = 600;
    private const double PillHeight = 46;
    private const double BaseDpi = 96.0;

    // Transparent margin around the pill so the soft shadow is not clipped.
    // There is no top padding: the notch and concave ears sit flush with the
    // work-area top. The horizontal margin also reserves the 12px ears.
    private const double HudShadowPadding = 8;
    private const double HudHorizontalPadding = 12;
    private const double ExpandMorphDurationMs = 200;
    private const double ContractMorphDurationMs = 160;
    private const double ContentFadeDurationMs = 130;
    private const double ContentSettleOffset = 3;
    private const double NotchCornerRadius = 22;
    // The 9-slice backdrop pieces overlap by 2px so the semi-transparent
    // surface never shows antialiased seams while the silhouette animates.
    private const double BackdropOverlap = 2;
    private const double SettingsPanelMaxHeight = 320;
    // Wide enough for medallion + step text (MaxWidth 248) + progress track
    // (248 wide) + the 32px close/stop button + column spacing + pill padding,
    // so the × is never clipped at the right edge and the step text + track
    // align flush-left together across the running notch.
    private const double RunningPillWidth = 380;
    private const double RunningProgressTrackWidth = 248;
    private const double RunningProgressHighlightWidth = 56;

    private const int GwlWndProc = -4;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const long WsCaption = 0x00C00000L;
    private const long WsBorder = 0x00800000L;
    private const long WsDlgFrame = 0x00400000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsExWindowEdge = 0x00000100L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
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
    private const uint SwpNoCopyBits = 0x0100;

    private const uint WmEraseBackground = 0x0014;
    private const uint WmKeyDown = 0x0100;
    private const uint WmHotkey = 0x0312;
    private const int VkEscape = 0x1B;
    private const int HotkeyId = 0x5344;
    private const int VoiceHotkeyId = 0x5345;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint VoiceVirtualKey = 0x56; // V
    private const int GclpHbrBackground = -10;
    private const int NullBrush = 5;

    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint WineventOutOfContext = 0x0000;
    private const int SwShowNoActivate = 4;
    private const int SwShow = 5;
    private const int SwHide = 0;
    private const int SwRestore = 9;
    private static readonly IntPtr HwndTopmost = new IntPtr(-1);

    private readonly IntPtr _hwnd;
    private HotkeySettings _hotkeySettings = new();
    private HotkeySettings _voiceHotkeySettings = new();
    private readonly IStartupRegistration _startupRegistration;
    private SettingsStore? _settingsStore;
    private AppSettings _settings = new();
    private IRunLog? _runLog;
    private Func<string, bool>? _hasKey;
    private UpdateService? _updateService;
    private UpdateManifest? _pendingUpdate;
    private bool _loadingSettings;
    private bool _isTestingConnection;
    private bool _detailsExpanded;
    private readonly ToolTip _hotkeyToolTip;
    private readonly ToolTip _closeButtonToolTip;
    private readonly WndProcDelegate _wndProcDelegate;
    private readonly WinEventDelegate _winEventDelegate;
    private IntPtr _originalWndProc;
    private IntPtr _foregroundHook;
    private IntPtr _minimizeEndHook;
    private IntPtr _escapeHook;
    private LowLevelKeyboardProc? _escapeHookDelegate;
    private XamlRoot? _xamlRoot;
    private Windows.UI.Composition.Compositor? _compositor;
    private Windows.UI.Composition.CompositionBrush? _transparentWindowBrush;
    private Microsoft.UI.Composition.Compositor? _shadowCompositor;
    private Microsoft.UI.Composition.SpriteVisual? _shadowVisual;
    private Microsoft.UI.Composition.DropShadow? _shadowDropShadow;
    private Storyboard? _morphStoryboard;
    private Stopwatch? _morphClock;
    private Microsoft.UI.Composition.Visual? _morphContentVisual;
    private bool _isMorphing;
    private bool _morphShrinkAtEnd;
    private HudState _morphTargetState = HudState.Collapsed;
    private double _morphBasisWidth;
    private double _morphBasisHeight;
    private double _morphStartWidth;
    private double _morphStartHeight;
    private double _morphEndWidth;
    private double _morphEndHeight;
    private double _morphDurationMs;
    private EasingMode _morphEasingMode;
    private double _morphContentStartOpacity;
    private double _morphContentStartY;
    private double _morphContentDurationMs;
    private EasingMode _morphContentEasingMode;
    private static IntPtr _dispatcherQueueController = IntPtr.Zero;
    private bool _hotkeyRegistered;
    private bool _voiceHotkeyRegistered;
    private readonly Audio.Win32AudioRecorder _voiceRecorder = new();
    private bool _isWorking;
    private bool _isShown;
    private bool _rocketFallbackApplied;
    private string _statusText = "Ready";
    private string? _expandedOutcome;
    private string _titleText = "SplashDown";
    private Color _statusColor = HudStatusColors.Ready;
    private Color _effectiveStatusColor = HudStatusColors.Ready;
    private double _progressPercent;
    private bool _isRunning;
    private bool _isSettingsOpen;
    private string? _runningStep;
    private double? _runningProgress;
    private Storyboard? _runningProgressStoryboard;
    private bool _runningLayoutApplied;

    public HudState State { get; private set; } = HudState.Collapsed;
    public string ConfirmationDescription { get; private set; } = string.Empty;
    public string LastAnswer { get; private set; } = string.Empty;
    public bool IsWorking => _isWorking;
    public bool IsRunning => _isRunning;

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
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? PromptSubmitted;

    public event Action<byte[]>? VoiceAudioSubmitted;
    public event Action? StopRequested;
    // Retained but no longer raised by the HUD; settings are opened via the system tray / main window in a future task.
#pragma warning disable CS0067 // Intentionally unused until the tray/main-window settings flow lands.
    public event Action? SettingsRequested;
#pragma warning restore CS0067
    public event Action? QuickStartGuideRequested;
    public event Action<bool>? ConfirmationDecided;
    public event Action<string>? PlaceholderSettingClicked;
    public event Func<string, string, string?, string?, bool?, AiSaveResult>? AiSaveRequested;
    public event Func<string, string, string?, Task<AiTestResult>>? TestConnectionRequested;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    public HudWindow(IStartupRegistration? startupRegistration = null)
    {
        InitializeComponent();
        TryApplyAppIcon();
        SettingsIcon.Glyph = "\uE9E9";
        CloseIcon.Glyph = "\uE711";
        SystemBackdrop = null;
        ExtendsContentIntoTitleBar = true;

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _hotkeySettings = new HotkeySettings();
        _startupRegistration = startupRegistration ?? new WindowsStartupRegistration();
        _wndProcDelegate = HudWndProc;
        _winEventDelegate = OnWinEvent;

        ConfigureWindow();
        ApplyDwmAttributes(_hwnd);
        ApplyStylesForState(State);
        RefreshNonClientFrame();
        RemoveWindowBackgroundBrush();
        SubclassWindowProc();
        RegisterGlobalHotkey();
        UpdateVoiceHotkey();
        InstallWinEventHooks();

        _hotkeyToolTip = new ToolTip
        {
            Content = $"{_titleText} \u2014 {_hotkeySettings.DisplayText}",
            Placement = PlacementMode.Top,
        };
        ToolTipService.SetToolTip(PillBorder, _hotkeyToolTip);
        _closeButtonToolTip = new ToolTip
        {
            Content = HudOutcome.CloseAutomationName,
            Placement = PlacementMode.Top,
        };
        ToolTipService.SetToolTip(CloseButton, _closeButtonToolTip);
        PillBorder.PointerEntered += PillBorder_PointerEntered;
        PillBorder.PointerExited += PillBorder_PointerExited;

        RootGrid.Loaded += OnRootGridLoaded;
        RootGrid.ActualThemeChanged += OnRootGridActualThemeChanged;
        PillBorder.SizeChanged += OnPillBorderSizeChanged;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        SetTitle("SplashDown");
        SetStatus("Ready", HudStatusColors.Ready);
        ApplySettingsToUi();
        UpdateActionLabels();
        ApplyStateVisuals(State);
        PositionWindow(_hwnd);
    }

    /// <summary>
    /// Binds the non-secret preferences store to the settings rows and shows
    /// the persisted values. API keys are never loaded into UI from disk.
    /// </summary>
    public void InitializeSettings(SettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
        _settings = settingsStore.Settings;
        ApplyTheme(_settings.Theme);
        ApplySettingsToUi();
        ApplyStateVisuals(State);
        RegisterGlobalHotkey();
        UpdateVoiceHotkey();
        if (_settings.OpenAtLogin)
        {
            // Keep the registry in sync with the persisted preference.
            _startupRegistration.TrySetEnabled(true, out _);
        }
    }

    /// <summary>
    /// Binds the run log used for the diagnostics viewer and the failure
    /// details affordance. Never exposes API key material.
    /// </summary>
    public void InitializeRunLog(IRunLog runLog)
    {
        ArgumentNullException.ThrowIfNull(runLog);
        _runLog = runLog;
        UpdateResultPanel();
    }

    /// <summary>
    /// Binds the provider key-presence probe used to show per-provider
    /// "key saved" indicators without ever echoing the key itself.
    /// </summary>
    public void InitializeKeyPresence(Func<string, bool>? hasKey)
    {
        _hasKey = hasKey;
        ApplySettingsToUi();
        if (SelectedProviderFromCombo() is { } provider)
        {
            UpdateAiKeyStatus(provider);
        }
    }

    public void SetTitle(string title)
    {
        _titleText = title ?? string.Empty;
        _hotkeyToolTip.Content = $"{_titleText} \u2014 {_hotkeySettings.DisplayText}";
    }

    public void SetStatus(string text, Color color)
    {
        _statusText = text ?? string.Empty;
        _statusColor = color;
        _effectiveStatusColor = color;
        StatusTextBlock.Text = _statusText;
        ApplyStatusBrush(_effectiveStatusColor);
        UpdateResultPanel();

        // While running the pill size is fixed and the status text is hidden;
        // do not resize the window on transient phase/status updates.
        if (_isShown && State == HudState.Collapsed && !_isRunning)
        {
            PositionWindow(_hwnd);
        }
    }

    /// <summary>
    /// Surfaces the planner/model response as the HUD's last answer.
    /// </summary>
    public void ShowResult(string text)
    {
        // Final defense: never render raw planner JSON (or empty text) in the
        // pill. JSON stays in the run log for diagnostics.
        if (string.IsNullOrWhiteSpace(text) || PlannerText.LooksLikeJson(text))
        {
            _runLog?.Log("hud", "suppressed non-answer result text");
            return;
        }

        LastAnswer = text.Trim();
        if (ResultTextBlock is not null)
        {
            ResultTextBlock.Text = LastAnswer;
            _detailsExpanded = false;
            ErrorDetailsText.Text = string.Empty;
            ErrorDetailsText.Visibility = Visibility.Collapsed;
            DetailsButton.Content = "Details";
            UpdateResultPanel();
        }

        if (_isShown && !_isRunning)
        {
            PositionWindow(_hwnd);
        }
    }

    private void UpdateResultPanel()
    {
        if (ResultPanel is null || ResultTextBlock is null || DetailsButton is null)
        {
            return;
        }

        var hasAnswer = !string.IsNullOrWhiteSpace(ResultTextBlock.Text);
        var lastError = _runLog?.LastError;
        var hasError = _statusColor.Equals(HudStatusColors.Error) &&
                       !string.IsNullOrWhiteSpace(lastError);

        // Terminal outcomes must stay readable while the pill is expanded,
        // not only in the collapsed status row.
        var outcome = HudOutcome.ForExpanded(
            _expandedOutcome,
            _isRunning,
            State != HudState.Collapsed);
        var alignOutcomeWithInput = HudOutcome.ShouldAlignExpandedOutcomeWithInput(
            State == HudState.ExpandedInput);
        if (ExpandedOutcomeTextBlock is not null)
        {
            ExpandedOutcomeTextBlock.Text = outcome ?? string.Empty;
            AutomationProperties.SetName(
                ExpandedOutcomeTextBlock,
                HudOutcome.AutomationName(outcome));
            ExpandedOutcomeTextBlock.Visibility = outcome is null
                ? Visibility.Collapsed
                : Visibility.Visible;
            ExpandedOutcomeTextBlock.HorizontalAlignment = alignOutcomeWithInput
                ? HorizontalAlignment.Left
                : HorizontalAlignment.Center;
            ExpandedOutcomeTextBlock.TextAlignment = alignOutcomeWithInput
                ? TextAlignment.Left
                : TextAlignment.Center;
            ExpandedOutcomeTextBlock.Margin = new Thickness(
                HudOutcome.ExpandedOutcomeLeftMargin(alignOutcomeWithInput),
                0,
                0,
                0);
        }

        DetailsButton.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
        if (!hasError)
        {
            _detailsExpanded = false;
            ErrorDetailsText.Visibility = Visibility.Collapsed;
            ErrorDetailsText.Text = string.Empty;
            DetailsButton.Content = "Details";
        }
        else if (_detailsExpanded)
        {
            ErrorDetailsText.Text = lastError;
            ErrorDetailsText.Visibility = Visibility.Visible;
        }

        ResultPanel.Visibility = (!_isRunning && (hasAnswer || hasError || outcome is not null))
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (StatusTextBlock is not null)
        {
            var idleMargins = HudOutcome.IdleStatusMargins(
                ResultPanel.Visibility == Visibility.Visible);
            StatusTextBlock.Margin = new Thickness(idleMargins.Left, 0, idleMargins.Right, 0);
        }
    }

    private void DetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runLog?.LastError is not { Length: > 0 } error)
        {
            return;
        }

        _detailsExpanded = !_detailsExpanded;
        DetailsButton.Content = _detailsExpanded ? "Hide details" : "Details";
        ErrorDetailsText.Text = _detailsExpanded ? error : string.Empty;
        ErrorDetailsText.Visibility = _detailsExpanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateResultPanel();
        if (_isShown && !_isRunning)
        {
            PositionWindow(_hwnd);
        }
    }

    /// <summary>
    /// Terminal/idle HUD update: clears any running feedback (and its fixed
    /// layout) before showing a single idle status message.
    /// </summary>
    public void SetIdle(string text, Color color)
    {
        ClearRunning();
        _expandedOutcome = text;
        SetStatus(text, color);
        if (_isShown)
        {
            PositionWindow(_hwnd);
        }
    }

    public void SetProgress(double percent)
    {
        ProgressPercent = percent;
    }

    public void SetRunning(string step, double? progress = null)
    {
        var wasRunning = _isRunning;
        _isRunning = true;
        _expandedOutcome = null;
        _runningStep = step ?? string.Empty;
        _runningProgress = progress;
        RunningStepText.Text = _runningStep;
        ApplyStateVisuals(State);
        if (!wasRunning)
        {
            EnterRunningLayout();
            InstallEscapeHook();
        }

        UpdateRunningVisual();
    }

    public void SetProgress(double? progress)
    {
        _runningProgress = progress;
        UpdateRunningVisual();
    }

    private void UpdateRunningVisual()
    {
        RunningPanel.Visibility = (_isRunning && State != HudState.ExpandedConfirm)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!_isRunning)
        {
            StopRunningProgressAnimation();
            return;
        }

        if (_runningProgress.HasValue && _runningProgress.Value >= 0 && _runningProgress.Value <= 1)
        {
            ShowDeterminateProgress(_runningProgress.Value);
        }
        else
        {
            StartRunningProgressAnimation();
        }
    }

    private void ShowDeterminateProgress(double progress)
    {
        StopRunningProgressAnimation();
        RunningProgressFill.Visibility = Visibility.Visible;
        RunningProgressHighlight.Visibility = Visibility.Collapsed;
        RunningProgressScale.ScaleX = Math.Clamp(progress, 0d, 1d);
    }

    private void StartRunningProgressAnimation()
    {
        StopRunningProgressAnimation();
        RunningProgressFill.Visibility = Visibility.Collapsed;
        RunningProgressHighlight.Visibility = Visibility.Visible;
        RunningProgressTranslate.X = -RunningProgressHighlightWidth;

        // Render-transform animation only: no Width/Height/Margin/Size changes
        // so the pill and track never trigger a layout pass or resize the window.
        var animation = new DoubleAnimation
        {
            From = -RunningProgressHighlightWidth,
            To = RunningProgressTrackWidth,
            Duration = new Duration(TimeSpan.FromSeconds(1.0)),
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Storyboard.SetTarget(animation, RunningProgressTranslate);
        Storyboard.SetTargetProperty(animation, "X");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        _runningProgressStoryboard = storyboard;
        storyboard.Begin();
    }

    private void StopRunningProgressAnimation()
    {
        if (_runningProgressStoryboard is not null)
        {
            _runningProgressStoryboard.Stop();
            _runningProgressStoryboard = null;
        }

        RunningProgressTranslate.X = -RunningProgressHighlightWidth;
    }

    private void EnterRunningLayout()
    {
        if (_runningLayoutApplied)
        {
            return;
        }

        _runningLayoutApplied = true;
        StopMorph();

        // Compute the running pill size once, then hold it for the whole run.
        PillBorder.Width = RunningPillWidth;
        UpdatePillChrome();
        if (_isShown)
        {
            PositionWindow(_hwnd);
        }
    }

    private void ExitRunningLayout()
    {
        if (!_runningLayoutApplied)
        {
            return;
        }

        _runningLayoutApplied = false;
        PillBorder.Width = double.NaN;
        UpdatePillChrome();
    }

    private void ClearRunning()
    {
        _isRunning = false;
        _runningStep = null;
        _runningProgress = null;
        StopRunningProgressAnimation();
        RunningPanel.Visibility = Visibility.Collapsed;
        RunningStepText.Text = string.Empty;
        RunningProgressFill.Visibility = Visibility.Collapsed;
        RunningProgressHighlight.Visibility = Visibility.Collapsed;
        RunningProgressScale.ScaleX = 0;
        ExitRunningLayout();
        UninstallEscapeHook();

        // Re-apply visuals for the current state: after a run the pill is
        // usually collapsed, and the terminal status row must become visible
        // again instead of leaving an empty pill.
        ApplyStateVisuals(State);
    }

    public void SetWorking(bool working)
    {
        _isWorking = working;
        // No-op retained for orchestrator compatibility; visual working-state shown via progress bar (item #5).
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

    private void RocketImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (_rocketFallbackApplied)
        {
            return;
        }

        _rocketFallbackApplied = true;
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "rocket.png");
        if (System.IO.File.Exists(path))
        {
            RocketImage.Source = new BitmapImage(new Uri(path));
        }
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
        QueueTopAlignment();

        // Silent background update check on launch (Option A): once per
        // session after the HUD is shown and not blocked by the Start Guide,
        // delay ~3s then check silently without interrupting startup.
        if (_settings is not null && !string.IsNullOrWhiteSpace(_settings.UpdateManifestUrl))
        {
            _ = Task.Delay(TimeSpan.FromSeconds(3)).ContinueWith(_ =>
            {
                _ = CheckForUpdateSilentlyAsync();
            }, TaskScheduler.Default);
        }
    }

    private async Task CheckForUpdateSilentlyAsync()
    {
        try
        {
            var service = new UpdateService();
            var result = await service.CheckForUpdateAsync(
                _settings!.UpdateManifestUrl, CancellationToken.None);
            if (result.Status != UpdateCheckStatus.UpdateAvailable ||
                result.Manifest is null)
            {
                return;
            }

            _pendingUpdate = result.Manifest;
            if (UpdatesValueText is not null)
            {
                UpdatesValueText.Text = $"Update v{result.Manifest.Version}";
            }

            if (UpdatesStatusText is not null)
            {
                UpdatesStatusText.Text = result.Message;
            }

            if (UpdatesInstallButton is not null)
            {
                UpdatesInstallButton.Visibility = Visibility.Visible;
            }

            if (DispatcherQueue.HasThreadAccess)
            {
                NotifyLaunchUpdate(result);
            }
            else
            {
                DispatcherQueue.TryEnqueue(() => NotifyLaunchUpdate(result));
            }
        }
        catch
        {
            // Swallow offline/HTTP/timeout exceptions silently.
        }
    }

    private void NotifyLaunchUpdate(UpdateCheckResult result)
    {
        if (result.Manifest is null || !HudOutcome.ShouldNotifyLaunchUpdate(
                _isRunning,
                _voiceRecorder.IsRecording,
                false,
                State,
                _expandedOutcome))
        {
            return;
        }

        ShowResult(
            $"Update v{result.Manifest.Version} available — open Settings → Updates.");
    }

    /// <summary>
    /// Hides the HUD while the dedicated Start Guide window is in front.
    /// </summary>
    public void HideForGuide()
    {
        if (!_isShown)
        {
            return;
        }

        _isShown = false;
        _ = ShowWindow(_hwnd, SwHide);
    }

    /// <summary>
    /// Shows and foregrounds the HUD after the Start Guide closes, keeping
    /// the collapsed pill's non-activating style once it is in front.
    /// </summary>
    public void ShowAndActivate()
    {
        _isShown = true;
        if (State != HudState.Collapsed)
        {
            Collapse();
        }

        var extendedStyle = GetWindowLongPtr(_hwnd, GwlExStyle).ToInt64();
        extendedStyle &= ~WsExNoActivate;
        SetWindowLongPtr(_hwnd, GwlExStyle, new IntPtr(extendedStyle));
        _ = ShowWindow(_hwnd, SwShow);
        _ = SetForegroundWindow(_hwnd);
        Activate();
        UpdateWindow(_hwnd);
        PositionWindow(_hwnd);
        ApplyStylesForState(State);
        QueueTopAlignment();
    }

    /// <summary>
    /// Re-reads non-secret preferences and key-presence indicators after the
    /// Start Guide saved changes from its own window.
    /// </summary>
    public void RefreshAfterSetup()
    {
        if (_settingsStore is not null)
        {
            _settings = _settingsStore.Settings;
        }

        ApplySettingsToUi();
        UpdateVoiceHotkey();
        ApplyStateVisuals(State);
        if (SelectedProviderFromCombo() is { } provider)
        {
            UpdateAiKeyStatus(provider);
        }
    }

    private void TryApplyAppIcon()
    {
        try
        {
            AppWindow.IsShownInSwitchers = true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown taskbar visibility failed: {ex.GetType().Name}");
        }

        try
        {
            var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "rocket.ico");
            if (System.IO.File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown icon load failed: {ex.GetType().Name}");
        }
    }

    public void Collapse()
    {
        if (State == HudState.Collapsed)
        {
            return;
        }

        _isSettingsOpen = false;
        TransitionTo(HudState.Collapsed);
    }

    public void ExpandToInput()
    {
        if (!_isRunning)
        {
            var presentation = HudOutcome.OnExpandToInput(HasUsablePlanner());
            _expandedOutcome = presentation.ExpandedOutcome;
            SetStatus(presentation.StatusText, HudStatusColors.Ready);
        }
        else
        {
            _expandedOutcome = null;
        }

        // Reopening the pill must never show a stale terminal outcome (for
        // example "Stopped." left over from a cancelled run).
        _expandedOutcome = null;
        ExpandedOutcomeTextBlock.Visibility = Visibility.Collapsed;

        TransitionTo(HudState.ExpandedInput);
        FocusWindow();
        FocusActiveInputControl();
    }

    private bool HasUsablePlanner()
    {
        if (_hasKey is null)
        {
            return true;
        }

        var provider = SelectedProviderFromCombo() ??
                       AiProviderCatalog.Normalize(_settings.SelectedProvider);
        return HasStoredKey(provider);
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
        ConfirmButton.Content = "Confirm";
        CancelButton.Content = "Cancel";
    }

    private void TransitionTo(HudState state)
    {
        State = state;
        if (state != HudState.Collapsed)
        {
            _hotkeyToolTip.IsOpen = false;
        }

        // Collapsing is not a stop request: a run submitted from the input
        // pill keeps its running indicator while orchestration proceeds.
        ApplyStateVisuals(state);
        UpdateActionLabels();
        ApplyStylesForState(state);
        MorphPillToState();
    }

    private void ApplyStateVisuals(HudState state)
    {
        var collapsed = state == HudState.Collapsed;
        StatusTextBlock.Visibility = (collapsed && !_isRunning)
            ? Visibility.Visible
            : Visibility.Collapsed;
        InputPanel.Visibility = (state == HudState.ExpandedInput && !_isRunning)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RunningPanel.Visibility = (_isRunning && state != HudState.ExpandedConfirm)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ConfirmationDescriptionText.Visibility = state == HudState.ExpandedConfirm
            ? Visibility.Visible
            : Visibility.Collapsed;
        SettingsToggleButton.Visibility = state == HudState.ExpandedInput
            ? Visibility.Visible
            : Visibility.Collapsed;
        VoiceButton.Visibility = HudOutcome.ShouldShowMicButton(
            state == HudState.ExpandedInput,
            _isRunning,
            _settings.VoiceEnabled)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ConfirmButton.Visibility = state == HudState.ExpandedConfirm
            ? Visibility.Visible
            : Visibility.Collapsed;
        CancelButton.Visibility = state == HudState.ExpandedConfirm
            ? Visibility.Visible
            : Visibility.Collapsed;
        var isRecording = _voiceRecorder.IsRecording;
        CloseButton.Visibility = HudOutcome.ShouldShowCloseButton(
            collapsed,
            _isRunning,
            isRecording)
            ? Visibility.Visible
            : Visibility.Collapsed;
        var closeLabel = HudOutcome.CloseButtonLabel(_isRunning, isRecording);
        AutomationProperties.SetName(CloseButton, closeLabel);
        _closeButtonToolTip.Content = closeLabel;

        // Running feedback wins over settings browsing; the panel returns after the run.
        SettingsPanel.Visibility = (_isSettingsOpen && state == HudState.ExpandedInput && !_isRunning)
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateResultPanel();
    }

    private void FocusActiveInputControl()
    {
        if (State == HudState.ExpandedConfirm)
        {
            ConfirmButton.Focus(FocusState.Programmatic);
            return;
        }

        if (State != HudState.ExpandedInput)
        {
            return;
        }

        if (_isRunning)
        {
            CloseButton.Focus(FocusState.Programmatic);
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
        else
        {
            // Keep presses inside the pill from bubbling to the root click-away handler.
            e.Handled = true;
        }
    }

    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (State != HudState.Collapsed)
        {
            e.Handled = true;
            Collapse();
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
        if (e.Key != VirtualKey.Escape)
        {
            return;
        }

        e.Handled = true;

        var isRecording = _voiceRecorder.IsRecording;
        if (isRecording)
        {
            _voiceRecorder.Cancel();
            ClearRunning();
            SetStatus(StatusNarrator.For(StatusPhase.Ready), HudStatusColors.Ready);
            return;
        }

        if (_isRunning)
        {
            try
            {
                StopRequested?.Invoke();
            }
            finally
            {
                ClearRunning();
                _expandedOutcome = null;
                ExpandedOutcomeTextBlock.Visibility = Visibility.Collapsed;
                SetStatus(StatusNarrator.For(StatusPhase.Ready), HudStatusColors.Ready);
                if (State != HudState.Collapsed)
                {
                    Collapse();
                }
            }

            return;
        }

        if (State != HudState.Collapsed)
        {
            Collapse();
        }
    }

    private static bool IsShiftDown()
    {
        var state = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        return (state & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
    }

    private void OnSettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        _isSettingsOpen = !_isSettingsOpen;
        if (!_isSettingsOpen)
        {
            CloseAiSubPanel();
            CloseDiagnosticsPanel();
            CloseUpdatesPanel();
            CloseShortcutPanel();
        }

        RefreshSettingsPanelLayout();
    }

    private void UpdateLayoutForState()
    {
        ApplyStateVisuals(State);
        MorphPillToState();
    }

    private void RefreshSettingsPanelLayout()
    {
        ApplyStateVisuals(State);
        MorphPillToState();
    }

    private void PlaceholderSetting_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key })
        {
            PlaceholderSettingClicked?.Invoke(key);
        }
    }

    private void QuitSetting_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void QuickStartGuide_Click(object sender, RoutedEventArgs e)
    {
        CloseAiSubPanel();
        CloseDiagnosticsPanel();
        CloseUpdatesPanel();
        CloseShortcutPanel();
        _isSettingsOpen = false;
        Collapse();
        QuickStartGuideRequested?.Invoke();
    }

    private void YourAiSetting_Click(object sender, RoutedEventArgs e)
    {
        var provider = AiProviderCatalog.Normalize(_settings.SelectedProvider);
        UpdateProviderKeyIndicators();
        SelectProviderInCombo(provider);
        LoadThinkingChoices(provider);

        AiApiKeyPasswordBox.Password = string.Empty;
        AiConnectionResultText.Text = string.Empty;
        AiConnectionResultText.Foreground = TextSecondaryBrushProbe.Background;
        UpdateAiKeyStatus(provider);
        CloseDiagnosticsPanel();
        CloseUpdatesPanel();
        CloseShortcutPanel();
        SettingsRowsPanel.Visibility = Visibility.Collapsed;
        DiagnosticsPanel.Visibility = Visibility.Collapsed;
        AiSettingsPanel.Visibility = Visibility.Visible;
        SettingsScrollViewer.ChangeView(null, 0, null);
        RefreshSettingsPanelLayout();
        AiProviderComboBox.Focus(FocusState.Programmatic);
    }

    private void AiBackButton_Click(object sender, RoutedEventArgs e)
    {
        CloseAiSubPanel();
        RefreshSettingsPanelLayout();
    }

    private void CloseAiSubPanel()
    {
        if (AiSettingsPanel is null || SettingsRowsPanel is null)
        {
            return;
        }

        AiSettingsPanel.Visibility = Visibility.Collapsed;
        SettingsRowsPanel.Visibility = Visibility.Visible;
        if (AiApiKeyPasswordBox is not null)
        {
            AiApiKeyPasswordBox.Password = string.Empty;
        }

        if (AiConnectionResultText is not null)
        {
            AiConnectionResultText.Text = string.Empty;
        }

        if (AiKeyStatusText is not null)
        {
            AiKeyStatusText.Text = string.Empty;
        }
    }

    private void DiagnosticsSetting_Click(object sender, RoutedEventArgs e)
    {
        CloseAiSubPanel();
        CloseUpdatesPanel();
        CloseShortcutPanel();
        RefreshDiagnosticsText();
        SettingsRowsPanel.Visibility = Visibility.Collapsed;
        DiagnosticsPanel.Visibility = Visibility.Visible;
        SettingsScrollViewer.ChangeView(null, 0, null);
        RefreshSettingsPanelLayout();
    }

    private void DiagnosticsBackButton_Click(object sender, RoutedEventArgs e)
    {
        CloseDiagnosticsPanel();
        CloseUpdatesPanel();
        RefreshSettingsPanelLayout();
    }

    private void CloseDiagnosticsPanel()
    {
        if (DiagnosticsPanel is null || SettingsRowsPanel is null)
        {
            return;
        }

        DiagnosticsPanel.Visibility = Visibility.Collapsed;
        if (AiSettingsPanel is null || AiSettingsPanel.Visibility != Visibility.Visible)
        {
            SettingsRowsPanel.Visibility = Visibility.Visible;
        }
    }

    private void CloseUpdatesPanel()
    {
        if (UpdatesPanel is null || SettingsRowsPanel is null)
        {
            return;
        }

        UpdatesPanel.Visibility = Visibility.Collapsed;
        if (AiSettingsPanel is null || AiSettingsPanel.Visibility != Visibility.Visible)
        {
            SettingsRowsPanel.Visibility = Visibility.Visible;
        }
    }

    private void RefreshUpdatesVersionText()
    {
        if (UpdatesValueText is not null)
        {
            UpdatesValueText.Text = "v" + UpdateService.CurrentVersionString;
        }

        if (UpdatesVersionText is not null)
        {
            UpdatesVersionText.Text = "v" + UpdateService.CurrentVersionString;
        }
    }

    private void UpdatesSetting_Click(object sender, RoutedEventArgs e)
    {
        CloseAiSubPanel();
        CloseDiagnosticsPanel();
        CloseShortcutPanel();
        RefreshUpdatesVersionText();
        SettingsRowsPanel.Visibility = Visibility.Collapsed;
        UpdatesPanel.Visibility = Visibility.Visible;
        SettingsScrollViewer.ChangeView(null, 0, null);
        RefreshSettingsPanelLayout();
    }

    private void UpdatesBackButton_Click(object sender, RoutedEventArgs e)
    {
        CloseUpdatesPanel();
        RefreshSettingsPanelLayout();
    }

    private UpdateService GetUpdateService()
    {
        if (_updateService is null)
        {
            _updateService = new UpdateService();
        }

        return _updateService;
    }

    private async void UpdatesCheckButton_Click(object sender, RoutedEventArgs e)
    {
        _pendingUpdate = null;
        if (UpdatesInstallButton is not null)
        {
            UpdatesInstallButton.Visibility = Visibility.Collapsed;
        }

        if (UpdatesCheckButton is not null)
        {
            UpdatesCheckButton.IsEnabled = false;
        }

        if (UpdatesStatusText is not null)
        {
            UpdatesStatusText.Text = "Checking for updates…";
        }

        try
        {
            var service = GetUpdateService();
            var result = await service.CheckForUpdateAsync(_settings.UpdateManifestUrl, CancellationToken.None);
            if (UpdatesStatusText is not null)
            {
                UpdatesStatusText.Text = result.Message;
            }

            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Manifest is not null)
            {
                _pendingUpdate = result.Manifest;
                if (UpdatesInstallButton is not null)
                {
                    UpdatesInstallButton.Visibility = Visibility.Visible;
                }
            }
        }
        finally
        {
            if (UpdatesCheckButton is not null)
            {
                UpdatesCheckButton.IsEnabled = true;
            }
        }
    }

    private async void UpdatesInstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null)
        {
            return;
        }

        if (UpdatesInstallButton is not null)
        {
            UpdatesInstallButton.IsEnabled = false;
            UpdatesInstallButton.Content = "Downloading…";
        }

        if (UpdatesCheckButton is not null)
        {
            UpdatesCheckButton.IsEnabled = false;
        }

        if (UpdatesStatusText is not null)
        {
            UpdatesStatusText.Text = "Downloading update…";
        }

        try
        {
            var service = GetUpdateService();
            var installDirectory = System.Reflection.Assembly.GetEntryAssembly()?.Location is null
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetEntryAssembly()!.Location)!;
            var downloadDirectory = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SplashDown",
                "updates-download");
            var result = await service.DownloadAndVerifyAsync(
                _pendingUpdate,
                downloadDirectory,
                CancellationToken.None,
                new Progress<int>(pct =>
                {
                    if (UpdatesStatusText is not null)
                    {
                        UpdatesStatusText.Text = $"Downloading update… {pct}%";
                    }
                }));

            if (!result.Success)
            {
                if (UpdatesStatusText is not null)
                {
                    UpdatesStatusText.Text = result.Message;
                }

                return;
            }

            if (result.FilePath is null)
            {
                return;
            }

            if (UpdatesStatusText is not null)
            {
                UpdatesStatusText.Text = "Installing update & restarting…";
            }

            if (UpdatesInstallButton is not null)
            {
                UpdatesInstallButton.Content = "Restarting…";
            }

            service.StageAndScheduleRestart(result.FilePath, installDirectory, Environment.ProcessId);
            Close();
        }
        catch (Exception ex)
        {
            if (UpdatesStatusText is not null)
            {
                UpdatesStatusText.Text = "Update failed: " + ex.Message;
            }
        }
        finally
        {
            if (UpdatesInstallButton is not null)
            {
                UpdatesInstallButton.Content = "Download & Install";
                UpdatesInstallButton.IsEnabled = true;
            }

            if (UpdatesCheckButton is not null)
            {
                UpdatesCheckButton.IsEnabled = true;
            }
        }
    }

    private void RefreshDiagnosticsText()
    {
        if (DiagnosticsTextBlock is null)
        {
            return;
        }

        var log = _runLog;
        if (log is null)
        {
            DiagnosticsTextBlock.Text = "No diagnostics captured yet.";
            return;
        }

        var builder = new StringBuilder();
        builder.AppendLine("Last error:");
        builder.AppendLine(string.IsNullOrWhiteSpace(log.LastError) ? "(none)" : log.LastError);
        builder.AppendLine();
        builder.AppendLine("Last raw response:");
        builder.AppendLine(string.IsNullOrWhiteSpace(log.LastRawResponse) ? "(none)" : log.LastRawResponse);
        builder.AppendLine();
        builder.AppendLine("Recent log:");
        var tail = log.ReadTail(FileRunLog.DefaultTailLines);
        builder.AppendLine(string.IsNullOrWhiteSpace(tail) ? "(empty)" : tail);
        DiagnosticsTextBlock.Text = builder.ToString().TrimEnd();
    }

    private void DiagnosticsCopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            RefreshDiagnosticsText();
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(DiagnosticsTextBlock.Text ?? string.Empty);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown diagnostics copy failed: {ex.GetType().Name}");
        }
    }

    private void DiagnosticsOpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = (_runLog as FileRunLog)?.LogDirectory ?? FileRunLog.DefaultLogDirectory;
            System.IO.Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{directory}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown open log folder failed: {ex.GetType().Name}");
        }
    }

    private void AiProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings)
        {
            return;
        }

        if (AiApiKeyPasswordBox is not null)
        {
            AiApiKeyPasswordBox.Password = string.Empty;
        }

        var provider = SelectedProviderFromCombo();
        if (provider is not null)
        {
            LoadThinkingChoices(provider);
            UpdateAiKeyStatus(provider);
        }

        AiConnectionResultText.Text = string.Empty;
        AiConnectionResultText.Foreground = TextSecondaryBrushProbe.Background;
    }

    /// <summary>
    /// Shows the thinking level only for providers that support it and selects
    /// the persisted level (default medium).
    /// </summary>
    private void LoadThinkingChoices(string provider)
    {
        if (AiThinkingRow is null || AiThinkingComboBox is null)
        {
            return;
        }

        if (!ModelCatalog.SupportsThinking(provider))
        {
            AiThinkingRow.Visibility = Visibility.Collapsed;
            return;
        }

        AiThinkingRow.Visibility = Visibility.Visible;
        AiThinkingComboBox.ItemsSource = ModelCatalog.ThinkingLevels.ToList();
        AiThinkingComboBox.SelectedItem =
            ModelCatalog.NormalizeThinkingLevel(_settings.ThinkingLevel);
    }

    private void UpdateProviderKeyIndicators()
    {
        if (AiProviderComboBox is null)
        {
            return;
        }

        foreach (var item in AiProviderComboBox.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } comboItem &&
                AiProviderCatalog.IsKnown(tag))
            {
                var id = AiProviderCatalog.Normalize(tag);
                var name = AiProviderCatalog.DisplayName(id);
                var label = id switch
                {
                    AiProviderCatalog.Gemini => "Gemini (Required)",
                    AiProviderCatalog.Groq => "Groq (Required)",
                    _ => name
                };
                comboItem.Content = HasStoredKey(id)
                    ? $"{label} \u00B7 key saved"
                    : label;
            }
        }
    }

    private void UpdateAiKeyStatus(string provider)
    {
        if (AiKeyStatusText is null)
        {
            return;
        }

        var hasKey = HasStoredKey(provider);
        if (string.Equals(provider, AiProviderCatalog.Gemini, StringComparison.OrdinalIgnoreCase))
        {
            AiKeyStatusText.Text = hasKey
                ? "Key saved."
                : "Required for Live voice, Judge & rescue. No key saved.";
        }
        else if (string.Equals(provider, AiProviderCatalog.Groq, StringComparison.OrdinalIgnoreCase))
        {
            AiKeyStatusText.Text = hasKey
                ? "Key saved."
                : "Required for instant fallback & escalation when Google is busy. No key saved.";
        }
        else
        {
            AiKeyStatusText.Text = hasKey ? "Key saved." : "No key saved.";
        }
        if (AiApiKeyPasswordBox is not null)
        {
            AiApiKeyPasswordBox.PlaceholderText = hasKey
                ? "Key saved \u2014 leave blank to keep"
                : "API key";
        }
    }

    private bool HasStoredKey(string provider)
    {
        try
        {
            return _hasKey?.Invoke(provider) == true;
        }
        catch
        {
            return false;
        }
    }

    private string? SelectedProviderFromCombo()
    {
        if (AiProviderComboBox.SelectedItem is ComboBoxItem { Tag: string tag } &&
            AiProviderCatalog.IsKnown(tag))
        {
            return AiProviderCatalog.Normalize(tag);
        }

        return null;
    }

    private void SelectProviderInCombo(string provider)
    {
        _loadingSettings = true;
        try
        {
            foreach (var item in AiProviderComboBox.Items)
            {
                if (item is ComboBoxItem { Tag: string tag } &&
                    string.Equals(tag, provider, StringComparison.OrdinalIgnoreCase))
                {
                    AiProviderComboBox.SelectedItem = item;
                    return;
                }
            }

            if (AiProviderComboBox.Items.Count > 0)
            {
                AiProviderComboBox.SelectedIndex = 0;
            }
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void AiSaveButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = SelectedProviderFromCombo() ?? AiProviderCatalog.Normalize(_settings.SelectedProvider);
        var model = ModelCatalog.DefaultModel(provider);
        var thinking = AiThinkingRow?.Visibility == Visibility.Visible
            ? AiThinkingComboBox.SelectedItem as string
            : null;
        var apiKey = AiApiKeyPasswordBox.Password;
        var handler = AiSaveRequested;

        AiSaveResult result;
        if (handler is null)
        {
            result = new AiSaveResult(false, false, "Couldn't save your settings. Try again.");
        }
        else
        {
            try
            {
                // Cross-provider backup is compulsory in the UI.
                result = handler(provider, model, apiKey, thinking, true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SplashDown AI settings save failed: {ex.GetType().Name}");
                result = new AiSaveResult(false, false, "Couldn't save your settings. Try again.");
            }
        }

        if (!result.Success)
        {
            ShowAiResult(result.Message, success: false);
            return;
        }

        AiApiKeyPasswordBox.Password = string.Empty;
        var missingGemini =
            !string.Equals(provider, AiProviderCatalog.Gemini, StringComparison.OrdinalIgnoreCase) &&
            !HasStoredKey(AiProviderCatalog.Gemini);
        var missingGroq =
            !string.Equals(provider, AiProviderCatalog.Groq, StringComparison.OrdinalIgnoreCase) &&
            !HasStoredKey(AiProviderCatalog.Groq);
        if (missingGemini)
        {
            AiConnectionResultText.Text =
                "Saved. Add a Gemini key too for Live voice & visual verification.";
            AiConnectionResultText.Foreground = TextSecondaryBrushProbe.Background;
        }
        else if (missingGroq)
        {
            AiConnectionResultText.Text =
                "Saved. Add a Groq key too for instant fallback & escalation.";
            AiConnectionResultText.Foreground = TextSecondaryBrushProbe.Background;
        }
        else
        {
            AiConnectionResultText.Text = string.Empty;
            CloseAiSubPanel();
        }

        if (_settingsStore is not null)
        {
            _settings = _settingsStore.Settings;
        }

        ApplySettingsToUi();
        UpdateProviderKeyIndicators();
        UpdateAiKeyStatus(provider);
        RefreshSettingsPanelLayout();

        // Drop the no-key idle nudge once a key is saved; otherwise keep the
        // friendly setup hint visible.
        var idle = result.PlannerAvailable
            ? StatusNarrator.For(StatusPhase.Ready)
            : StatusNarrator.For(StatusPhase.ReadyNoKey);
        SetIdle(idle, HudStatusColors.Ready);
    }

    private async void AiTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isTestingConnection)
        {
            return;
        }

        var provider = SelectedProviderFromCombo() ?? AiProviderCatalog.Normalize(_settings.SelectedProvider);
        var model = ModelCatalog.DefaultModel(provider);
        var apiKey = AiApiKeyPasswordBox.Password;
        var handler = TestConnectionRequested;
        if (handler is null)
        {
            ShowAiResult("Couldn't connect. Check the key/provider.", success: false);
            return;
        }

        _isTestingConnection = true;
        AiTestButton.IsEnabled = false;
        AiSaveButton.IsEnabled = false;
        AiConnectionResultText.Text = "Testing connection…";
        AiConnectionResultText.Foreground = TextSecondaryBrushProbe.Background;

        try
        {
            var result = await handler(provider, model, apiKey);
            var message = string.IsNullOrWhiteSpace(result?.Message)
                ? "Couldn't connect. Check the key/provider."
                : result.Message;
            ShowAiResult(message, result?.Success == true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown connection test failed: {ex.GetType().Name}");
            ShowAiResult("Couldn't connect. Check the key/provider.", success: false);
        }
        finally
        {
            _isTestingConnection = false;
            AiTestButton.IsEnabled = true;
            AiSaveButton.IsEnabled = true;
        }
    }

    private void ShowAiResult(string message, bool success)
    {
        AiConnectionResultText.Text = message;
        var brush = ResolveStatusBrush(success ? HudStatusColors.Ready : HudStatusColors.Error);
        if (brush is not null)
        {
            AiConnectionResultText.Foreground = brush;
        }
    }

    private void VoiceSetting_Click(object sender, RoutedEventArgs e)
    {
        _settings.VoiceEnabled = !_settings.VoiceEnabled;
        PersistSettings();
        UpdateVoiceHotkey();
        ApplySettingsToUi();
        ApplyStateVisuals(State);
    }

    private void SpeakRepliesSetting_Click(object sender, RoutedEventArgs e)
    {
        var current = SpeakRepliesMode.Normalize(_settings.SpeakReplies);
        _settings.SpeakReplies = current switch
        {
            SpeakRepliesMode.WhenSpokenTo => SpeakRepliesMode.Always,
            SpeakRepliesMode.Always => SpeakRepliesMode.Off,
            _ => SpeakRepliesMode.WhenSpokenTo
        };
        PersistSettings();
        ApplySettingsToUi();
    }

    private void ThemeSetting_Click(object sender, RoutedEventArgs e)
    {
        var next = SettingsStore.NormalizeTheme(_settings.Theme) switch
        {
            SettingsStore.ThemeSystem => SettingsStore.ThemeLight,
            SettingsStore.ThemeLight => SettingsStore.ThemeDark,
            _ => SettingsStore.ThemeSystem
        };
        _settings.Theme = next;
        PersistSettings();
        ApplySettingsToUi();
        ApplyTheme(next);
    }

    /// <summary>
    /// Applies a theme to the HUD immediately. The Start Guide calls this while
    /// it is open so a theme picked there updates the pill without a restart.
    /// </summary>
    public void ApplyTheme(string? theme)
    {
        var normalized = SettingsStore.NormalizeTheme(theme);
        if (RootGrid is not null)
        {
            RootGrid.RequestedTheme = SettingsStore.ToElementTheme(normalized);
        }

        if (ThemeValueText is not null)
        {
            ThemeValueText.Text = normalized;
        }
    }

    private void VoiceButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleVoiceCapture();
    }

    /// <summary>
    /// Push-to-talk: first press starts the mic and shows a listening state,
    /// second press sends the PCM, and Esc cancels cleanly.
    /// </summary>
    private void ToggleVoiceCapture()
    {
        if (_voiceRecorder.IsRecording)
        {
            var pcm = _voiceRecorder.StopAndGetPcm16k();
            SetRunning("Thinking…");
            _runLog?.Log("voice", $"captured bytes={pcm.Length}");
            if (pcm.Length > 0)
            {
                VoiceAudioSubmitted?.Invoke(pcm);
            }

            return;
        }

        if (!_voiceRecorder.TryStart(out var error))
        {
            var message = error ?? "No working microphone found.";
            _runLog?.Log("voice", $"start failed reason=\"{message}\"");
            SetStatus(message, HudStatusColors.Error);
            return;
        }

        _runLog?.Log("voice", "listening");
        InstallEscapeHook();
        SetRunning("Listening… (Ctrl+Alt+V to send)");
    }

    private void UpdateVoiceHotkey()
    {
        if (_voiceHotkeyRegistered)
        {
            _ = UnregisterHotKey(_hwnd, VoiceHotkeyId);
            _voiceHotkeyRegistered = false;
        }

        if (!_settings.VoiceEnabled)
        {
            return;
        }

        if (!HotkeySettings.TryParse(_settings.VoiceShortcut, out var parsed, out _))
        {
            _ = HotkeySettings.TryParse("Ctrl+Alt+V", out parsed, out _);
        }

        _voiceHotkeySettings = parsed;
        _voiceHotkeyRegistered = RegisterHotKey(
            _hwnd,
            VoiceHotkeyId,
            (uint)_voiceHotkeySettings.Modifiers,
            _voiceHotkeySettings.VirtualKey);
    }

    private void ShortcutSetting_Click(object sender, RoutedEventArgs e)
    {
        CloseAiSubPanel();
        CloseDiagnosticsPanel();
        CloseUpdatesPanel();
        SettingsRowsPanel.Visibility = Visibility.Collapsed;
        ShortcutSettingsPanel.Visibility = Visibility.Visible;
        SummonShortcutComboBox.Text = _settings.Shortcut;
        VoiceShortcutComboBox.Text = _settings.VoiceShortcut;
        ShortcutStatusText.Text = string.Empty;
        SettingsScrollViewer.ChangeView(null, 0, null);
        RefreshSettingsPanelLayout();
    }

    private void ShortcutBackButton_Click(object sender, RoutedEventArgs e)
    {
        CloseShortcutPanel();
        RefreshSettingsPanelLayout();
    }

    private void CloseShortcutPanel()
    {
        if (ShortcutSettingsPanel is not null)
        {
            ShortcutSettingsPanel.Visibility = Visibility.Collapsed;
        }

        if (SettingsRowsPanel is not null)
        {
            SettingsRowsPanel.Visibility = Visibility.Visible;
        }
    }

    private void ShortcutResetButton_Click(object sender, RoutedEventArgs e)
    {
        SummonShortcutComboBox.Text = "Ctrl+Alt+Space";
        VoiceShortcutComboBox.Text = "Ctrl+Alt+V";
        ShortcutStatusText.Text = "Defaults restored. Press Save to apply.";
    }

    private void ShortcutComboBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not ComboBox combo)
        {
            return;
        }

        var keyName = CaptureKeyName(e.Key);
        if (keyName is null)
        {
            return;
        }

        var parts = new List<string>();
        if (IsKeyDown(VirtualKey.Control))
        {
            parts.Add("Ctrl");
        }

        if (IsKeyDown(VirtualKey.Menu))
        {
            parts.Add("Alt");
        }

        if (IsKeyDown(VirtualKey.Shift))
        {
            parts.Add("Shift");
        }

        if (IsKeyDown(VirtualKey.LeftWindows) || IsKeyDown(VirtualKey.RightWindows))
        {
            parts.Add("Win");
        }

        e.Handled = true;
        if (parts.Count == 0)
        {
            ShortcutStatusText.Text = "Hold Ctrl, Alt, Shift or Win with the key.";
            return;
        }

        parts.Add(keyName);
        combo.Text = string.Join("+", parts);
    }

    private static bool IsKeyDown(VirtualKey key)
    {
        var state = InputKeyboardSource.GetKeyStateForCurrentThread(key);
        return (state & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
    }

    private static string? CaptureKeyName(VirtualKey key)
    {
        var code = (int)key;
        if (code == 0x20)
        {
            return "Space";
        }

        if (code == 0x09)
        {
            return "Tab";
        }

        if (code == 0x0D)
        {
            return "Enter";
        }

        if ((code >= 0x30 && code <= 0x39) || (code >= 0x41 && code <= 0x5A))
        {
            return ((char)code).ToString();
        }

        if (code >= 0x70 && code <= 0x7B)
        {
            return $"F{code - 0x70 + 1}";
        }

        return null;
    }

    private void ShortcutSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseShortcut(SummonShortcutComboBox.Text, out var summon, out var summonError))
        {
            ShortcutStatusText.Text = summonError;
            return;
        }

        if (!TryParseShortcut(VoiceShortcutComboBox.Text, out var voice, out var voiceError))
        {
            ShortcutStatusText.Text = voiceError;
            return;
        }

        if (string.Equals(summon.DisplayText, voice.DisplayText, StringComparison.OrdinalIgnoreCase))
        {
            ShortcutStatusText.Text = "Use different shortcuts for summon and voice.";
            return;
        }

        var previousSummon = _hotkeySettings;
        var previousVoice = _voiceHotkeySettings;
        UnregisterAllHotkeys();

        var summonOk = RegisterHotKey(
            _hwnd,
            HotkeyId,
            (uint)summon.Modifiers,
            summon.VirtualKey);
        var voiceOk = !_settings.VoiceEnabled ||
                      RegisterHotKey(
                          _hwnd,
                          VoiceHotkeyId,
                          (uint)voice.Modifiers,
                          voice.VirtualKey);
        if (!summonOk || !voiceOk)
        {
            if (summonOk)
            {
                _ = UnregisterHotKey(_hwnd, HotkeyId);
            }

            if (voiceOk && _settings.VoiceEnabled)
            {
                _ = UnregisterHotKey(_hwnd, VoiceHotkeyId);
            }

            // Roll back to the shortcuts that were working before.
            _hotkeySettings = previousSummon;
            _voiceHotkeySettings = previousVoice;
            _hotkeyRegistered = RegisterHotKey(
                _hwnd,
                HotkeyId,
                (uint)previousSummon.Modifiers,
                previousSummon.VirtualKey);
            _voiceHotkeyRegistered = _settings.VoiceEnabled &&
                RegisterHotKey(
                    _hwnd,
                    VoiceHotkeyId,
                    (uint)previousVoice.Modifiers,
                    previousVoice.VirtualKey);
            ShortcutStatusText.Text = "That shortcut is already in use by another app.";
            return;
        }

        _hotkeySettings = summon;
        _voiceHotkeySettings = voice;
        _hotkeyRegistered = summonOk;
        _voiceHotkeyRegistered = voiceOk;
        _settings.Shortcut = summon.DisplayText;
        _settings.VoiceShortcut = voice.DisplayText;
        PersistSettings();
        ApplySettingsToUi();
        _hotkeyToolTip.Content = $"{_titleText} \u2014 {_hotkeySettings.DisplayText}";
        ShortcutStatusText.Text = "Saved.";
    }

    private static bool TryParseShortcut(
        string? text,
        out HotkeySettings settings,
        out string error)
    {
        if (HotkeySettings.TryParse(text, out settings, out var parsedError))
        {
            error = string.Empty;
            return true;
        }

        error = parsedError ?? "Enter a valid shortcut.";
        return false;
    }

    private void UnregisterAllHotkeys()
    {
        if (_hotkeyRegistered)
        {
            _ = UnregisterHotKey(_hwnd, HotkeyId);
            _hotkeyRegistered = false;
        }

        if (_voiceHotkeyRegistered)
        {
            _ = UnregisterHotKey(_hwnd, VoiceHotkeyId);
            _voiceHotkeyRegistered = false;
        }
    }

    private void OpenAtLoginToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || sender is not ToggleSwitch toggle)
        {
            return;
        }

        var requested = toggle.IsOn;
        var applied = HudOutcome.ApplyOpenAtLogin(
            _startupRegistration,
            requested,
            _settings.OpenAtLogin,
            out var error);
        if (applied != requested)
        {
            _loadingSettings = true;
            try
            {
                toggle.IsOn = _settings.OpenAtLogin;
            }
            finally
            {
                _loadingSettings = false;
            }

            SetStatus(error ?? "Couldn't update Windows startup.", HudStatusColors.Error);
            return;
        }

        _settings.OpenAtLogin = applied;
        PersistSettings();
    }

    private static string NextOption(string[] options, string? current)
    {
        var index = Array.FindIndex(
            options,
            option => string.Equals(option, current, StringComparison.OrdinalIgnoreCase));
        return options[(index + 1) % options.Length];
    }

    private void PersistSettings()
    {
        if (_settingsStore is null)
        {
            return;
        }

        try
        {
            _settingsStore.Save(_settings);
            _settings = _settingsStore.Settings;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown settings save failed: {ex.GetType().Name}");
        }
    }

    private void ApplySettingsToUi()
    {
        _loadingSettings = true;
        try
        {
            var provider = AiProviderCatalog.Normalize(_settings.SelectedProvider);
            YourAiValueText.Text =
                HasStoredKey(AiProviderCatalog.Gemini) &&
                HasStoredKey(AiProviderCatalog.Groq)
                    ? "Gemini + Groq"
                    : AiProviderCatalog.DisplayName(provider);
            VoiceValueText.Text = _settings.VoiceEnabled ? "On" : "Off";
            SpeakRepliesValueText.Text = SpeakRepliesMode.Normalize(_settings.SpeakReplies);
            ShortcutValueText.Text = _settings.Shortcut;
            OpenAtLoginToggle.IsOn = _settings.OpenAtLogin;
            ApplyTheme(_settings.Theme);
            UpdateProviderKeyIndicators();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (State == HudState.ExpandedConfirm)
        {
            ResolveConfirmation(true);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (State == HudState.ExpandedConfirm)
        {
            ResolveConfirmation(false);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        var isRecording = _voiceRecorder.IsRecording;
        if (HudOutcome.ShouldCancelRecordingOnClose(isRecording))
        {
            _voiceRecorder.Cancel();
            ClearRunning();
            _expandedOutcome = null;
            ExpandedOutcomeTextBlock.Visibility = Visibility.Collapsed;
            SetStatus(StatusNarrator.For(StatusPhase.Ready), HudStatusColors.Ready);
            return;
        }

        if (HudOutcome.ShouldStopRunOnClose(_isRunning, isRecording))
        {
            try
            {
                StopRequested?.Invoke();
            }
            finally
            {
                ClearRunning();
                _expandedOutcome = StatusNarrator.For(StatusPhase.Ready);
                SetStatus(StatusNarrator.For(StatusPhase.Ready), HudStatusColors.Ready);
                if (State != HudState.Collapsed)
                {
                    Collapse();
                }
            }

            return;
        }

        Collapse();
    }

    private void SubmitPrompt()
    {
        var prompt = PromptTextBox.Text.Trim();
        if (!HudOutcome.ShouldStartRunningOnSubmit(prompt))
        {
            return;
        }

        PromptTextBox.Text = string.Empty;
        SetRunning(HudOutcome.RunningOnSubmit());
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
        extendedStyle &= ~WsExToolWindow;
        extendedStyle |= WsExAppWindow;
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
        // Give the HUD a real Windows taskbar button (no tray icon): remove
        // the tool-window exclusion and mark it as a normal app window while
        // leaving the topmost flag untouched.
        var extendedStyle = GetWindowLongPtr(_hwnd, GwlExStyle).ToInt64();
        extendedStyle &= ~WsExToolWindow;
        extendedStyle |= WsExAppWindow;
        SetWindowLongPtr(_hwnd, GwlExStyle, new IntPtr(extendedStyle));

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
        UnregisterAllHotkeys();
        if (!HotkeySettings.TryParse(_settings.Shortcut, out var parsed, out _))
        {
            _ = HotkeySettings.TryParse("Ctrl+Alt+Space", out parsed, out _);
        }

        _hotkeySettings = parsed;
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

            InitializeShadow();
            RefreshThemeVisuals();
        }

        UpdatePillChrome();
        PositionWindow(_hwnd);
    }

    private void InitializeShadow()
    {
        if (_shadowVisual is not null)
        {
            return;
        }

        _shadowCompositor = ElementCompositionPreview.GetElementVisual(ShadowHost).Compositor;
        _shadowVisual = _shadowCompositor.CreateSpriteVisual();
        _shadowVisual.Brush = _shadowCompositor.CreateColorBrush(Color.FromArgb(0, 0, 0, 0));

        _shadowDropShadow = _shadowCompositor.CreateDropShadow();
        _shadowDropShadow.BlurRadius = 14f;
        _shadowDropShadow.Offset = new System.Numerics.Vector3(0f, 3f, 0f);
        _shadowDropShadow.SourcePolicy = CompositionDropShadowSourcePolicy.Default;
        _shadowDropShadow.Color = Color.FromArgb(255, 0, 0, 0);
        _shadowVisual.Shadow = _shadowDropShadow;

        ElementCompositionPreview.SetElementChildVisual(ShadowHost, _shadowVisual);
        UpdateShadowSize();
        UpdateShadowAppearance();
    }

    private void UpdateShadowSize()
    {
        if (_shadowVisual is null || _shadowCompositor is null)
        {
            return;
        }

        var width = (float)PillBorder.ActualWidth;
        var height = (float)PillBorder.ActualHeight;
        if (width <= 0f || height <= 0f)
        {
            return;
        }

        _shadowVisual.Size = new System.Numerics.Vector2(width, height);

        // Clip the shadow source near the notch silhouette so the soft shadow
        // follows the rounded corners instead of a rectangular bounding box.
        var geometry = _shadowCompositor.CreateRoundedRectangleGeometry();
        geometry.Size = new System.Numerics.Vector2(width, height);
        var radius = (float)NotchCornerRadius;
        geometry.CornerRadius = new System.Numerics.Vector2(radius, radius);
        _shadowVisual.Clip = _shadowCompositor.CreateGeometricClip(geometry);
    }

    private void UpdateShadowAppearance()
    {
        if (_shadowDropShadow is null || _shadowVisual is null || _shadowCompositor is null)
        {
            return;
        }

        if (GetNotchSurfaceBrush() is { } surfaceBrush)
        {
            var surface = surfaceBrush.Color;
            _shadowVisual.Brush = _shadowCompositor.CreateColorBrush(
                Color.FromArgb(128, surface.R, surface.G, surface.B));
        }

        _shadowDropShadow.Color = Color.FromArgb(255, 0, 0, 0);
        _shadowDropShadow.Opacity = RootGrid.ActualTheme == ElementTheme.Light ? 0.34f : 0.55f;
    }

    private SolidColorBrush? GetNotchSurfaceBrush()
    {
        return NotchSurfaceBrushProbe.Background as SolidColorBrush
            ?? PillBorder.Background as SolidColorBrush;
    }

    private void RefreshThemeVisuals()
    {
        ApplyStatusBrush(_effectiveStatusColor);
        UpdateShadowAppearance();

        // Keep the concave ears and the morph backdrop on the exact same theme
        // brush as the notch body when Light / Dark / System switches at runtime.
        var surfaceBrush = NotchSurfaceBrushProbe.Background as SolidColorBrush
            ?? PillBorder.Background as SolidColorBrush;
        if (LeftNotchEar is not null)
        {
            LeftNotchEar.Fill = surfaceBrush;
        }

        if (RightNotchEar is not null)
        {
            RightNotchEar.Fill = surfaceBrush;
        }

        if (PillBorder is not null)
        {
            if (_isMorphing)
            {
                PillBorder.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                if (surfaceBrush is not null)
                {
                    ApplyMorphBackdropBrush(surfaceBrush);
                }
            }
            else if (surfaceBrush is not null)
            {
                PillBorder.Background = surfaceBrush;
            }
        }

        if (AiConnectionResultText is not null && string.IsNullOrEmpty(AiConnectionResultText.Text))
        {
            AiConnectionResultText.Foreground = TextSecondaryBrushProbe.Background;
        }
    }

    private void OnRootGridActualThemeChanged(FrameworkElement sender, object args)
    {
        RefreshThemeVisuals();
        DispatcherQueue.TryEnqueue(RefreshThemeVisuals);
    }

    private void OnPillBorderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdatePillChrome();
        UpdateShadowSize();
    }

    private void UpdatePillChrome()
    {
        var width = PillBorder.ActualWidth;
        var height = PillBorder.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        // Flat top, rounded bottom corners: a top-center Dynamic Island notch.
        PillBorder.CornerRadius = new CornerRadius(0, 0, NotchCornerRadius, NotchCornerRadius);
    }

    private void MorphPillToState()
    {
        if (!_isShown || !RootGrid.IsLoaded)
        {
            StopMorph();
            ApplyRestingPillSize();
            UpdatePillChrome();
            PositionWindow(_hwnd);
            return;
        }

        var hadActiveMorph = _isMorphing;
        double currentWidth;
        double currentHeight;
        double currentLayoutWidth;
        double currentLayoutHeight;
        double contentStartOpacity;
        double contentStartY;

        if (hadActiveMorph)
        {
            var sampled = SampleActiveMorph();
            currentWidth = sampled.Width;
            currentHeight = sampled.Height;
            currentLayoutWidth = _morphBasisWidth;
            currentLayoutHeight = _morphBasisHeight;
            contentStartOpacity = sampled.ContentOpacity;
            contentStartY = sampled.ContentY;
        }
        else
        {
            currentWidth = PillBorder.ActualWidth;
            currentHeight = PillBorder.ActualHeight;
            if (currentWidth <= 0 || currentHeight <= 0)
            {
                ApplyRestingPillSize();
                UpdatePillChrome();
                PositionWindow(_hwnd);
                return;
            }

            currentLayoutWidth = currentWidth;
            currentLayoutHeight = currentHeight;
            contentStartOpacity = 0;
            contentStartY = ContentSettleOffset;
        }

        var target = MeasureTargetPillSize();
        var targetWidth = target.Width;
        var targetHeight = target.Height;
        if (_runningLayoutApplied && _isRunning)
        {
            targetWidth = Math.Max(targetWidth, RunningPillWidth);
        }

        if (targetWidth <= 0 || targetHeight <= 0)
        {
            CancelMorphVisuals(resetContent: true);
            ApplyRestingPillSize();
            UpdatePillChrome();
            PositionWindow(_hwnd);
            return;
        }

        var sizeChanged =
            Math.Abs(targetWidth - currentWidth) >= 0.5 ||
            Math.Abs(targetHeight - currentHeight) >= 0.5;
        if (!sizeChanged)
        {
            var oldBasisWidth = currentLayoutWidth;
            var oldBasisHeight = currentLayoutHeight;
            CancelMorphVisuals(resetContent: true);
            ApplyRestingPillSize();
            RootGrid.UpdateLayout();
            UpdatePillChrome();
            UpdateShadowSize();
            if (hadActiveMorph &&
                (Math.Abs(oldBasisWidth - targetWidth) >= 0.5 ||
                 Math.Abs(oldBasisHeight - targetHeight) >= 0.5))
            {
                PositionWindow(_hwnd);
            }
            else if (!hadActiveMorph)
            {
                PositionWindow(_hwnd);
            }

            return;
        }

        var expanding =
            (targetWidth + targetHeight) >= (currentWidth + currentHeight);
        var durationMs = expanding ? ExpandMorphDurationMs : ContractMorphDurationMs;
        var easingMode = expanding ? EasingMode.EaseOut : EasingMode.EaseInOut;

        // The backdrop and clip live in a stationary layout basis large enough
        // for both the starting and ending silhouettes. Only this basis is laid
        // out; every frame below is transform/opacity/clip-only on the GPU.
        var basisWidth = Math.Max(
            Math.Max(currentWidth, targetWidth),
            Math.Max(currentLayoutWidth, (2 * NotchCornerRadius) + 1));
        var basisHeight = Math.Max(
            Math.Max(currentHeight, targetHeight),
            Math.Max(currentLayoutHeight, NotchCornerRadius + 1));

        CancelMorphVisuals(resetContent: false);
        PillContent.Opacity = contentStartOpacity;
        PillContentTranslate.Y = contentStartY;
        PillContentLayout.HorizontalAlignment = HorizontalAlignment.Center;
        PillContentLayout.VerticalAlignment = VerticalAlignment.Top;
        PillContentLayout.Width = targetWidth;
        PillContentLayout.Height = targetHeight;
        MorphBackdrop.Width = basisWidth;
        MorphBackdrop.Height = basisHeight;
        MorphBackdropCanvas.Visibility = Visibility.Visible;

        var surfaceBrush = GetNotchSurfaceBrush();
        if (surfaceBrush is not null)
        {
            PillBorder.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            LeftNotchEar.Fill = surfaceBrush;
            RightNotchEar.Fill = surfaceBrush;
            ApplyMorphBackdropBrush(surfaceBrush);
        }

        PillBorder.Width = basisWidth;
        PillBorder.Height = basisHeight;

        var backdropInset = NotchCornerRadius - BackdropOverlap;
        var startLeft = (basisWidth - currentWidth) / 2;
        var endLeft = (basisWidth - targetWidth) / 2;
        var safeWidthRange = Math.Max(1, basisWidth - (2 * backdropInset));
        var safeHeightRange = Math.Max(1, basisHeight - backdropInset);
        var startScaleX = Math.Clamp((currentWidth - (2 * backdropInset)) / safeWidthRange, 0, 1);
        var endScaleX = Math.Clamp((targetWidth - (2 * backdropInset)) / safeWidthRange, 0, 1);
        var startScaleY = Math.Clamp((currentHeight - backdropInset) / safeHeightRange, 0, 1);
        var endScaleY = Math.Clamp((targetHeight - backdropInset) / safeHeightRange, 0, 1);
        var startTranslateY = currentHeight - basisHeight;
        var endTranslateY = targetHeight - basisHeight;

        // Seed the base transform values with the starting silhouette so an
        // interruption or cleanup can never flash the final or neutral pose.
        BackdropCenterScale.ScaleX = startScaleX;
        BackdropCenterScale.ScaleY = startScaleY;
        BackdropLeftStripScale.ScaleY = startScaleY;
        BackdropRightStripScale.ScaleY = startScaleY;
        BackdropLeftStripTranslate.X = startLeft;
        BackdropRightStripTranslate.X = -startLeft;
        BackdropBottomCenterScale.ScaleX = startScaleX;
        BackdropBottomCenterTranslate.Y = startTranslateY;
        BackdropBottomLeftCapTranslate.X = startLeft;
        BackdropBottomLeftCapTranslate.Y = startTranslateY;
        BackdropBottomRightCapTranslate.X = -startLeft;
        BackdropBottomRightCapTranslate.Y = startTranslateY;
        LeftEarTranslate.X = startLeft;
        RightEarTranslate.X = -startLeft;

        var grewLayout =
            basisWidth > currentLayoutWidth + 0.5 ||
            basisHeight > currentLayoutHeight + 0.5;
        RootGrid.UpdateLayout();
        if (grewLayout)
        {
            // Expand protocol: resize/move the HWND once, centered at the target
            // size, then arrange the tree at that stationary basis before the
            // first animated frame. Contract keeps the existing larger HWND.
            PositionWindow(_hwnd);
        }

        UpdateShadowSize();

        var storyboard = new Storyboard();
        AddMorphAnimation(storyboard, BackdropCenterScale, "ScaleX", startScaleX, endScaleX, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropCenterScale, "ScaleY", startScaleY, endScaleY, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropLeftStripScale, "ScaleY", startScaleY, endScaleY, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropRightStripScale, "ScaleY", startScaleY, endScaleY, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropLeftStripTranslate, "X", startLeft, endLeft, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropRightStripTranslate, "X", -startLeft, -endLeft, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropBottomCenterScale, "ScaleX", startScaleX, endScaleX, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropBottomCenterTranslate, "Y", startTranslateY, endTranslateY, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropBottomLeftCapTranslate, "X", startLeft, endLeft, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropBottomLeftCapTranslate, "Y", startTranslateY, endTranslateY, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropBottomRightCapTranslate, "X", -startLeft, -endLeft, durationMs, easingMode);
        AddMorphAnimation(storyboard, BackdropBottomRightCapTranslate, "Y", startTranslateY, endTranslateY, durationMs, easingMode);
        AddMorphAnimation(storyboard, LeftEarTranslate, "X", startLeft, endLeft, durationMs, easingMode);
        AddMorphAnimation(storyboard, RightEarTranslate, "X", -startLeft, -endLeft, durationMs, easingMode);
        AddMorphAnimation(storyboard, PillContent, "Opacity", contentStartOpacity, 1, ContentFadeDurationMs, EasingMode.EaseOut);
        AddMorphAnimation(storyboard, PillContentTranslate, "Y", contentStartY, 0, ContentFadeDurationMs, EasingMode.EaseOut);

        storyboard.Completed += OnMorphCompleted;
        _morphStoryboard = storyboard;
        _morphDurationMs = durationMs;
        _morphEasingMode = easingMode;
        _morphStartWidth = currentWidth;
        _morphStartHeight = currentHeight;
        _morphEndWidth = targetWidth;
        _morphEndHeight = targetHeight;
        _morphBasisWidth = basisWidth;
        _morphBasisHeight = basisHeight;
        _morphShrinkAtEnd =
            targetWidth < basisWidth - 0.5 ||
            targetHeight < basisHeight - 0.5;
        _morphTargetState = State;
        _morphContentStartOpacity = contentStartOpacity;
        _morphContentStartY = contentStartY;
        _morphContentDurationMs = ContentFadeDurationMs;
        _morphContentEasingMode = EasingMode.EaseOut;
        _isMorphing = true;
        _morphClock = Stopwatch.StartNew();

        StartShadowMorphAnimation(
            basisWidth,
            basisHeight,
            currentWidth,
            currentHeight,
            targetWidth,
            targetHeight,
            durationMs,
            easingMode);
        StartContentClipAnimation(
            basisWidth,
            basisHeight,
            currentWidth,
            currentHeight,
            targetWidth,
            targetHeight,
            durationMs,
            easingMode);
        storyboard.Begin();
    }

    private void OnMorphCompleted(object? sender, object e)
    {
        if (!_isMorphing || !ReferenceEquals(sender, _morphStoryboard))
        {
            return;
        }

        var targetState = _morphTargetState;
        if (State != targetState)
        {
            // A transition superseded this storyboard without cancelling it.
            // Settle at the current state rather than applying a stale collapse
            // shrink while a re-expand is in flight.
            CancelMorphVisuals(resetContent: true);
            ApplyRestingPillSize();
            RootGrid.UpdateLayout();
            UpdatePillChrome();
            UpdateShadowSize();
            PositionWindow(_hwnd);
            return;
        }

        var shrink = _morphShrinkAtEnd;
        var collapseFinished =
            targetState == HudState.Collapsed && State == HudState.Collapsed;
        CancelMorphVisuals(resetContent: true);
        ApplyRestingPillSize();
        RootGrid.UpdateLayout();
        UpdatePillChrome();
        UpdateShadowSize();

        if (shrink && (targetState != HudState.Collapsed || collapseFinished))
        {
            // Contract protocol: the GPU morph ran inside the stationary larger
            // HWND; shrink/recenter the HWND exactly once here.
            PositionWindow(_hwnd);
        }
    }

    private void StopMorph()
    {
        if (!_isMorphing && _morphStoryboard is null)
        {
            return;
        }

        CancelMorphVisuals(resetContent: true);
        PillContentLayout.HorizontalAlignment = HorizontalAlignment.Stretch;
        PillContentLayout.VerticalAlignment = VerticalAlignment.Stretch;
        PillContentLayout.Width = double.NaN;
        PillContentLayout.Height = double.NaN;
        PillBorder.Width = double.NaN;
        PillBorder.Height = double.NaN;
        UpdateShadowSize();
    }

    private void CancelMorphVisuals(bool resetContent)
    {
        if (_morphStoryboard is not null)
        {
            _morphStoryboard.Completed -= OnMorphCompleted;
            _morphStoryboard.Stop();
            _morphStoryboard = null;
        }

        if (_morphContentVisual is not null)
        {
            _morphContentVisual.Clip = null;
        }

        _morphContentVisual = null;
        _morphClock = null;
        _isMorphing = false;

        if (_shadowVisual is not null)
        {
            _shadowVisual.StopAnimation("Scale");
            _shadowVisual.Scale = System.Numerics.Vector3.One;
            _shadowVisual.CenterPoint = System.Numerics.Vector3.Zero;
        }

        if (resetContent)
        {
            PillContent.Opacity = 1;
            PillContentTranslate.Y = 0;
            HideMorphBackdropVisuals();
        }
    }

    private void HideMorphBackdropVisuals()
    {
        MorphBackdropCanvas.Visibility = Visibility.Collapsed;
        MorphBackdrop.Width = 0;
        MorphBackdrop.Height = 0;
        MorphBackdrop.Opacity = 1;
        BackdropCenterScale.ScaleX = 1;
        BackdropCenterScale.ScaleY = 1;
        BackdropLeftStripScale.ScaleY = 1;
        BackdropRightStripScale.ScaleY = 1;
        BackdropLeftStripTranslate.X = 0;
        BackdropRightStripTranslate.X = 0;
        BackdropBottomCenterScale.ScaleX = 1;
        BackdropBottomCenterTranslate.Y = 0;
        BackdropBottomLeftCapTranslate.X = 0;
        BackdropBottomLeftCapTranslate.Y = 0;
        BackdropBottomRightCapTranslate.X = 0;
        BackdropBottomRightCapTranslate.Y = 0;
        LeftEarTranslate.X = 0;
        RightEarTranslate.X = 0;
        if (NotchSurfaceBrushProbe.Background is { } surfaceBrush)
        {
            PillBorder.Background = surfaceBrush;
        }
    }

    private void ApplyRestingPillSize()
    {
        PillBorder.Width = _runningLayoutApplied && _isRunning ? RunningPillWidth : double.NaN;
        PillBorder.Height = double.NaN;
        PillContentLayout.HorizontalAlignment = HorizontalAlignment.Stretch;
        PillContentLayout.VerticalAlignment = VerticalAlignment.Stretch;
        PillContentLayout.Width = double.NaN;
        PillContentLayout.Height = double.NaN;
        PillContent.Opacity = 1;
        PillContentTranslate.Y = 0;
    }

    private (double Width, double Height) MeasureTargetPillSize()
    {
        var savedWidth = PillBorder.Width;
        var savedHeight = PillBorder.Height;
        var savedContentWidth = PillContentLayout.Width;
        var savedContentHeight = PillContentLayout.Height;
        PillBorder.Width = double.NaN;
        PillBorder.Height = double.NaN;
        PillContentLayout.Width = double.NaN;
        PillContentLayout.Height = double.NaN;
        try
        {
            var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var workArea = displayArea.WorkArea;
            var scale = GetRasterizationScale(_hwnd);
            if (!double.IsFinite(scale) || scale <= 0)
            {
                scale = 1.0;
            }

            var availableLogicalHeight = Math.Max(
                60,
                (workArea.Height / scale) - HudShadowPadding);
            var panelMaxHeight = Math.Clamp(
                availableLogicalHeight - PillHeight - 60,
                60,
                SettingsPanelMaxHeight);
            if (Math.Abs(SettingsScrollViewer.MaxHeight - panelMaxHeight) > 0.5)
            {
                SettingsScrollViewer.MaxHeight = panelMaxHeight;
            }

            PillBorder.Measure(new Windows.Foundation.Size(MaxPillWidth, double.PositiveInfinity));
            var desired = PillBorder.DesiredSize;
            var width = desired.Width > 0 ? desired.Width : 0;
            var height = desired.Height > 0 ? desired.Height : PillHeight;

            var maxLogicalHeight = workArea.Height / scale;
            var excess = (height + HudShadowPadding) - maxLogicalHeight;
            if (excess > 0 &&
                SettingsPanel.Visibility == Visibility.Visible &&
                SettingsScrollViewer.MaxHeight > 60)
            {
                var reduced = Math.Max(60, SettingsScrollViewer.MaxHeight - excess);
                if (reduced < SettingsScrollViewer.MaxHeight - 0.5)
                {
                    SettingsScrollViewer.MaxHeight = reduced;
                    PillBorder.Measure(new Windows.Foundation.Size(MaxPillWidth, double.PositiveInfinity));
                    desired = PillBorder.DesiredSize;
                    width = desired.Width > 0 ? desired.Width : 0;
                    height = desired.Height > 0 ? desired.Height : PillHeight;
                }
            }

            return (width, height);
        }
        finally
        {
            PillBorder.Width = savedWidth;
            PillBorder.Height = savedHeight;
            PillContentLayout.Width = savedContentWidth;
            PillContentLayout.Height = savedContentHeight;
        }
    }

    private (double Width, double Height, double ContentOpacity, double ContentY) SampleActiveMorph()
    {
        var elapsedMs = _morphClock?.Elapsed.TotalMilliseconds ?? _morphDurationMs;
        var t = _morphDurationMs > 0 ? Math.Clamp(elapsedMs / _morphDurationMs, 0, 1) : 1;
        var eased = EaseCubic(t, _morphEasingMode);
        var width = _morphStartWidth + (_morphEndWidth - _morphStartWidth) * eased;
        var height = _morphStartHeight + (_morphEndHeight - _morphStartHeight) * eased;

        var contentT = _morphContentDurationMs > 0
            ? Math.Clamp(elapsedMs / _morphContentDurationMs, 0, 1)
            : 1;
        var contentEased = EaseCubic(contentT, _morphContentEasingMode);
        var opacity = _morphContentStartOpacity + (1 - _morphContentStartOpacity) * contentEased;
        var y = _morphContentStartY * (1 - contentEased);
        return (width, height, opacity, y);
    }

    private static double EaseCubic(double t, EasingMode mode)
    {
        t = Math.Clamp(t, 0, 1);
        return mode switch
        {
            EasingMode.EaseIn => t * t * t,
            EasingMode.EaseOut => 1 - Math.Pow(1 - t, 3),
            _ => t < 0.5
                ? 4 * t * t * t
                : 1 - (4 * Math.Pow(1 - t, 3)),
        };
    }

    private static void AddMorphAnimation(
        Storyboard storyboard,
        DependencyObject target,
        string property,
        double from,
        double to,
        double durationMs,
        EasingMode easingMode)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = new CubicEase { EasingMode = easingMode },
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Children.Add(animation);
    }

    private void ApplyMorphBackdropBrush(SolidColorBrush surfaceBrush)
    {
        var surface = surfaceBrush.Color;
        var opaque = new SolidColorBrush(
            Color.FromArgb(255, surface.R, surface.G, surface.B));
        MorphBackdrop.Opacity = surface.A / 255.0;
        BackdropCenterBody.Background = opaque;
        BackdropLeftStrip.Background = opaque;
        BackdropRightStrip.Background = opaque;
        BackdropBottomCenter.Background = opaque;
        BackdropBottomLeftCap.Background = opaque;
        BackdropBottomRightCap.Background = opaque;
    }

    private void StartShadowMorphAnimation(
        double basisWidth,
        double basisHeight,
        double startWidth,
        double startHeight,
        double endWidth,
        double endHeight,
        double durationMs,
        EasingMode easingMode)
    {
        if (_shadowVisual is null || _shadowCompositor is null ||
            basisWidth <= 0 || basisHeight <= 0)
        {
            return;
        }

        _shadowVisual.StopAnimation("Scale");
        var start = new System.Numerics.Vector3(
            (float)(startWidth / basisWidth),
            (float)(startHeight / basisHeight),
            1f);
        var end = new System.Numerics.Vector3(
            (float)(endWidth / basisWidth),
            (float)(endHeight / basisHeight),
            1f);
        _shadowVisual.CenterPoint = new System.Numerics.Vector3(
            (float)(basisWidth / 2),
            0f,
            0f);
        _shadowVisual.Scale = start;

        var animation = _shadowCompositor.CreateVector3KeyFrameAnimation();
        animation.Duration = TimeSpan.FromMilliseconds(durationMs);
        const int steps = 12;
        for (var i = 0; i <= steps; i++)
        {
            var t = (float)i / steps;
            var eased = (float)EaseCubic(t, easingMode);
            animation.InsertKeyFrame(t, System.Numerics.Vector3.Lerp(start, end, eased));
        }

        _shadowVisual.StartAnimation("Scale", animation);
    }

    private void StartContentClipAnimation(
        double basisWidth,
        double basisHeight,
        double startWidth,
        double startHeight,
        double endWidth,
        double endHeight,
        double durationMs,
        EasingMode easingMode)
    {
        var visual = ElementCompositionPreview.GetElementVisual(PillContent);
        if (visual is null)
        {
            return;
        }

        var compositor = visual.Compositor;
        var clip = compositor.CreateInsetClip();
        var startLeft = Math.Max(0, (basisWidth - startWidth) / 2);
        var endLeft = Math.Max(0, (basisWidth - endWidth) / 2);
        var startBottom = Math.Max(0, basisHeight - startHeight);
        var endBottom = Math.Max(0, basisHeight - endHeight);
        clip.TopInset = 0;
        clip.LeftInset = (float)startLeft;
        clip.RightInset = (float)startLeft;
        clip.BottomInset = (float)startBottom;
        visual.Clip = clip;
        _morphContentVisual = visual;

        StartClipInsetAnimation(compositor, clip, "LeftInset", startLeft, endLeft, durationMs, easingMode);
        StartClipInsetAnimation(compositor, clip, "RightInset", startLeft, endLeft, durationMs, easingMode);
        StartClipInsetAnimation(compositor, clip, "BottomInset", startBottom, endBottom, durationMs, easingMode);
    }

    private static void StartClipInsetAnimation(
        Microsoft.UI.Composition.Compositor compositor,
        Microsoft.UI.Composition.InsetClip clip,
        string property,
        double from,
        double to,
        double durationMs,
        EasingMode easingMode)
    {
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = TimeSpan.FromMilliseconds(durationMs);
        const int steps = 12;
        for (var i = 0; i <= steps; i++)
        {
            var t = (double)i / steps;
            var value = (float)(from + (to - from) * EaseCubic(t, easingMode));
            animation.InsertKeyFrame((float)t, value);
        }

        clip.StartAnimation(property, animation);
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
        if (!double.IsFinite(scale) || scale <= 0)
        {
            scale = 1.0;
        }

        // The notch anchors flush to the top of the work area and expands
        // downward. On a short screen, trade height for a scrollable settings
        // list so the bottom edge never leaves the work area.
        var availableLogicalHeight = Math.Max(
            60,
            (workArea.Height / scale) - HudShadowPadding);
        var panelMaxHeight = Math.Clamp(
            availableLogicalHeight - PillHeight - 60,
            60,
            SettingsPanelMaxHeight);
        if (Math.Abs(SettingsScrollViewer.MaxHeight - panelMaxHeight) > 0.5)
        {
            SettingsScrollViewer.MaxHeight = panelMaxHeight;
        }

        PillBorder.Measure(new Windows.Foundation.Size(MaxPillWidth, double.PositiveInfinity));
        var desired = PillBorder.DesiredSize;
        var logicalWidth = desired.Width > 0 ? desired.Width : 0;
        var logicalHeight = desired.Height > 0 ? desired.Height : PillHeight;
        var totalLogicalWidth = logicalWidth + (HudHorizontalPadding * 2);
        var totalLogicalHeight = logicalHeight + HudShadowPadding;

        // If the settings panel is open and the measured content is still taller
        // than the work area, trim its scroll region and re-measure.
        var maxLogicalHeight = workArea.Height / scale;
        var excess = totalLogicalHeight - maxLogicalHeight;
        if (excess > 0 &&
            SettingsPanel.Visibility == Visibility.Visible &&
            SettingsScrollViewer.MaxHeight > 60)
        {
            var reduced = Math.Max(60, SettingsScrollViewer.MaxHeight - excess);
            if (reduced < SettingsScrollViewer.MaxHeight - 0.5)
            {
                SettingsScrollViewer.MaxHeight = reduced;
                PillBorder.Measure(new Windows.Foundation.Size(MaxPillWidth, double.PositiveInfinity));
                desired = PillBorder.DesiredSize;
                logicalWidth = desired.Width > 0 ? desired.Width : 0;
                logicalHeight = desired.Height > 0 ? desired.Height : PillHeight;
                totalLogicalWidth = logicalWidth + (HudHorizontalPadding * 2);
                totalLogicalHeight = logicalHeight + HudShadowPadding;
            }
        }

        // No top shadow inset is passed: the visible notch and ears must touch
        // workArea.Y with zero transparent padding above them.
        var placement = HudOutcome.ComputeTopCenterOrigin(
            workArea.X,
            workArea.Y,
            workArea.Width,
            workArea.Height,
            totalLogicalWidth,
            totalLogicalHeight,
            scale);

        PositionAndAlignWindow(hwnd, placement);
        RootGrid.UpdateLayout();
    }

    private static void PositionAndAlignWindow(IntPtr hwnd, HudPlacement placement)
    {
        var outerX = placement.X;
        var outerY = placement.Y;
        var outerWidth = placement.Width;
        var outerHeight = placement.Height;
        if (GetWindowRect(hwnd, out var windowRect))
        {
            var clientOrigin = new NativePoint();
            if (ClientToScreen(hwnd, ref clientOrigin))
            {
                outerX -= clientOrigin.X - windowRect.Left;
                outerY -= clientOrigin.Y - windowRect.Top;
            }

            if (GetClientRect(hwnd, out var clientRect) &&
                clientRect.Right > clientRect.Left &&
                clientRect.Bottom > clientRect.Top)
            {
                var borderWidth = (windowRect.Right - windowRect.Left) -
                    (clientRect.Right - clientRect.Left);
                var borderHeight = (windowRect.Bottom - windowRect.Top) -
                    (clientRect.Bottom - clientRect.Top);
                outerWidth += Math.Max(0, borderWidth);
                outerHeight += Math.Max(0, borderHeight);
            }
        }

        // Single atomic move+resize without the DWM copy-bits recomposition
        // flash: SWP_NOCOPYBITS forces a clean redraw of the stationary layout.
        SetWindowBounds(hwnd, outerX, outerY, outerWidth, outerHeight);

        // Verify the actual client top after the move. WinUI/DWM can settle a
        // small non-client top inset after the borderless window is first shown
        // or resized; nudge the outer rect once so the notch stays flush with
        // workArea.Y instead of showing a 2-3px wallpaper band above it.
        var actualClientOrigin = new NativePoint();
        if (ClientToScreen(hwnd, ref actualClientOrigin))
        {
            var correctedY = HudOutcome.ComputeTopCorrectedOuterY(
                placement.Y,
                actualClientOrigin.Y,
                outerY);
            if (correctedY != outerY)
            {
                SetWindowBounds(hwnd, outerX, correctedY, outerWidth, outerHeight);
            }
        }
    }

    private static void SetWindowBounds(
        IntPtr hwnd,
        int x,
        int y,
        int width,
        int height)
    {
        _ = SetWindowPos(
            hwnd,
            IntPtr.Zero,
            x,
            y,
            width,
            height,
            SwpNoZOrder | SwpNoActivate | SwpNoCopyBits);
    }

    private void QueueTopAlignment()
    {
        if (DispatcherQueue is not { } queue)
        {
            return;
        }

        queue.TryEnqueue(() =>
        {
            if (_isShown)
            {
                PositionWindow(_hwnd);
            }
        });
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

        if (msg == WmHotkey && wParam.ToInt64() == VoiceHotkeyId)
        {
            ToggleVoiceCapture();
            return IntPtr.Zero;
        }

        if (msg == WmKeyDown && wParam.ToInt32() == VkEscape &&
            _voiceRecorder.IsRecording)
        {
            _voiceRecorder.Cancel();
            ClearRunning();
            SetStatus(StatusNarrator.For(StatusPhase.Ready), HudStatusColors.Ready);
            return IntPtr.Zero;
        }

        if (msg == WmKeyDown && wParam.ToInt32() == VkEscape)
        {
            if (_isRunning)
            {
                try
                {
                    StopRequested?.Invoke();
                }
                finally
                {
                    ClearRunning();
                    _expandedOutcome = null;
                    ExpandedOutcomeTextBlock.Visibility = Visibility.Collapsed;
                    SetStatus(StatusNarrator.For(StatusPhase.Ready), HudStatusColors.Ready);
                    if (State != HudState.Collapsed)
                    {
                        Collapse();
                    }
                }

                return IntPtr.Zero;
            }

            if (State != HudState.Collapsed)
            {
                Collapse();
                return IntPtr.Zero;
            }
        }

        return CallWindowProc(_originalWndProc, hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// Pure, testable gate: returns true only for a physical (non-injected)
    /// VK_ESCAPE key-down. SplashDown's own SendInput Esc keys carry
    /// LLKHF_INJECTED (0x10) so they never cancel the app's own run.
    /// </summary>
    internal static bool ShouldTriggerPhysicalEscape(
        int nCode,
        IntPtr wParam,
        uint vkCode,
        uint flags)
    {
        const uint WmKeyDown = 0x0100;
        const uint WmSysKeyDown = 0x0104;
        const uint VkEscape = 0x1B;
        const uint LlKHfInjected = 0x10;

        return nCode >= 0 &&
               (wParam.ToInt32() == WmKeyDown || wParam.ToInt32() == WmSysKeyDown) &&
               vkCode == VkEscape &&
               (flags & LlKHfInjected) == 0;
    }

    private void InstallEscapeHook()
    {
        if (_escapeHook != IntPtr.Zero || _escapeHookDelegate is not null)
        {
            return;
        }

        _escapeHookDelegate = LowLevelKeyboardProcCallback;
        _escapeHook = SetWindowsHookEx(WhKeyboardLL, _escapeHookDelegate, IntPtr.Zero, 0);
        if (_escapeHook == IntPtr.Zero)
        {
            _escapeHookDelegate = null;
            Debug.WriteLine(
                $"SplashDown failed to install global Esc hook (Win32 error {Marshal.GetLastWin32Error()}).");
        }
    }

    private void UninstallEscapeHook()
    {
        if (_escapeHook != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_escapeHook);
            _escapeHook = IntPtr.Zero;
        }

        _escapeHookDelegate = null;
    }

    private IntPtr LowLevelKeyboardProcCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (!ShouldTriggerPhysicalEscape(
                nCode,
                wParam,
                (uint)Marshal.ReadInt32(lParam),
                (uint)Marshal.ReadInt32(lParam + 8)))
        {
            return CallNextHookEx(_escapeHook, nCode, wParam, lParam);
        }

        // Marshaled to UI thread so we can touch XAML and raise events safely.
        if (DispatcherQueue.HasThreadAccess)
        {
            HandlePhysicalEscape();
        }
        else
        {
            _ = DispatcherQueue.TryEnqueue(HandlePhysicalEscape);
        }

        // Return 1 to swallow the physical Esc so it does not reach other apps.
        return new IntPtr(1);
    }

    private void HandlePhysicalEscape()
    {
        var isRecording = _voiceRecorder.IsRecording;
        if (isRecording)
        {
            _voiceRecorder.Cancel();
            ClearRunning();
            SetStatus(StatusNarrator.For(StatusPhase.Ready), HudStatusColors.Ready);
            return;
        }

        if (_isRunning)
        {
            try
            {
                StopRequested?.Invoke();
            }
            finally
            {
                ClearRunning();
                _expandedOutcome = null;
                ExpandedOutcomeTextBlock.Visibility = Visibility.Collapsed;
                SetStatus(StatusNarrator.For(StatusPhase.Ready), HudStatusColors.Ready);
                if (State != HudState.Collapsed)
                {
                    Collapse();
                }
            }

            return;
        }

        if (State != HudState.Collapsed)
        {
            Collapse();
        }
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

        StopMorph();
        _shadowDropShadow = null;
        _shadowVisual = null;
        _shadowCompositor = null;

        if (_hotkeyRegistered)
        {
            _ = UnregisterHotKey(_hwnd, HotkeyId);
            _hotkeyRegistered = false;
        }

        if (_voiceHotkeyRegistered)
        {
            _ = UnregisterHotKey(_hwnd, VoiceHotkeyId);
            _voiceHotkeyRegistered = false;
        }

        _voiceRecorder.Dispose();

        if (_escapeHook != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_escapeHook);
            _escapeHook = IntPtr.Zero;
            _escapeHookDelegate = null;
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
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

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

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private const int WhKeyboardLL = 13;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook,
        LowLevelKeyboardProc lpfn,
        IntPtr hMod,
        uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(
        IntPtr hhk,
        int nCode,
        IntPtr wParam,
        IntPtr lParam);
}
