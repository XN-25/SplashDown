using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SplashDown.Cloud;
using SplashDown.Orchestration;
using Windows.Graphics;
using Windows.UI;

namespace SplashDown.App;

/// <summary>
/// Dedicated first-run setup window: saves provider keys to the credential
/// vault, records voice/startup preferences and marks the guide complete.
/// </summary>
public sealed partial class StartGuideWindow : Window
{
    private const double SetupWidth = 880;
    private const double SetupHeight = 620;
    private const double MinSetupWidth = 760;
    private const double MinSetupHeight = 540;
    private const double BaseDpi = 96.0;

    private static readonly string SavedKeyMask = new string('\u2022', 8);

    private readonly SettingsStore _settingsStore;
    private readonly IProviderSecretStore _secretStore;
    private readonly IStartupRegistration _startupRegistration;
    private readonly Func<string, string, string?, Task<AiTestResult>>? _testConnection;
    private readonly Action? _onFinished;
    private readonly Action<string>? _onThemeChanged;

    private bool _loading = true;
    private bool _testing;
    private bool _finishing;
    private bool _enforcingMinSize;
    private bool _closed;
    private double _scale = 1.0;
    private string _activeSection = "welcome";
    private string _geminiStatus = string.Empty;
    private bool? _geminiStatusSuccess;
    private string _groqStatus = string.Empty;
    private bool? _groqStatusSuccess;
    private string _footerStatus = string.Empty;
    private bool _footerStatusError;

    public StartGuideWindow(
        SettingsStore settingsStore,
        IProviderSecretStore secretStore,
        IStartupRegistration startupRegistration,
        Func<string, string, string?, Task<AiTestResult>>? testConnection = null,
        Action? onFinished = null,
        Action<string>? onThemeChanged = null)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _startupRegistration = startupRegistration ??
                               throw new ArgumentNullException(nameof(startupRegistration));
        _testConnection = testConnection;
        _onFinished = onFinished;
        _onThemeChanged = onThemeChanged;

        InitializeComponent();
        RootGrid.ActualThemeChanged += OnRootGridActualThemeChanged;
        ConfigureWindow();
        InitializeUi();
        GeminiKeyBox.PasswordChanged += GeminiKeyBox_PasswordChanged;
        GroqKeyBox.PasswordChanged += GroqKeyBox_PasswordChanged;
        Closed += OnWindowClosed;
    }

    private void ConfigureWindow()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide backdrop failed: {ex.GetType().Name}");
            BackdropFallback.Visibility = Visibility.Visible;
        }

        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide titlebar failed: {ex.GetType().Name}");
        }

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var scale = GetDpiForWindow(hwnd) / BaseDpi;
            if (scale <= 0)
            {
                scale = 1.0;
            }

            _scale = scale;
            var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = displayArea.WorkArea;
            var width = Math.Min((int)Math.Round(SetupWidth * scale), Math.Max(1, work.Width));
            var height = Math.Min((int)Math.Round(SetupHeight * scale), Math.Max(1, work.Height));
            AppWindow.Resize(new SizeInt32(width, height));
            var x = work.X + Math.Max(0, (work.Width - width) / 2);
            var y = work.Y + Math.Max(0, (work.Height - height) / 2);
            AppWindow.Move(new PointInt32(x, y));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide sizing failed: {ex.GetType().Name}");
        }

        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsResizable = true;
            }

            AppWindow.Changed += OnAppWindowChanged;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide resizing failed: {ex.GetType().Name}");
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
            Debug.WriteLine($"SplashDown guide icon load failed: {ex.GetType().Name}");
        }

        UpdateTitleBarColors();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidSizeChange || _enforcingMinSize)
        {
            return;
        }

        try
        {
            var scale = _scale > 0 ? _scale : 1.0;
            var minWidth = (int)Math.Round(MinSetupWidth * scale);
            var minHeight = (int)Math.Round(MinSetupHeight * scale);
            var size = sender.Size;
            if (size.Width >= minWidth && size.Height >= minHeight)
            {
                return;
            }

            _enforcingMinSize = true;
            try
            {
                sender.Resize(new SizeInt32(
                    Math.Max(size.Width, minWidth),
                    Math.Max(size.Height, minHeight)));
            }
            finally
            {
                _enforcingMinSize = false;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide min size failed: {ex.GetType().Name}");
        }
    }

    private void InitializeUi()
    {
        _loading = true;
        try
        {
            var settings = _settingsStore.Settings;
            ApplyThemeToWindow(settings.Theme, persist: false, notifyHud: false);
            VoiceModeToggle.IsOn = settings.VoiceEnabled;
            SelectSpeakReplies(settings.SpeakReplies);
            OpenAtLoginToggle.IsOn = _startupRegistration.IsEnabled() || settings.OpenAtLogin;

            var geminiSaved = HasSavedKey(AiProviderCatalog.Gemini);
            if (geminiSaved)
            {
                GeminiKeyBox.Password = SavedKeyMask;
            }

            GeminiSavedPill.Visibility = geminiSaved ? Visibility.Visible : Visibility.Collapsed;

            var groqSaved = HasSavedKey(AiProviderCatalog.Groq);
            if (groqSaved)
            {
                GroqKeyBox.Password = SavedKeyMask;
            }

            GroqSavedPill.Visibility = groqSaved ? Visibility.Visible : Visibility.Collapsed;

            RenderShortcutKeycaps();
            NavWelcome.IsChecked = true;
        }
        finally
        {
            _loading = false;
        }

        UpdateReadiness();
    }

    private void SelectSpeakReplies(string? mode)
    {
        var normalized = SpeakRepliesMode.Normalize(mode);
        foreach (var item in SpeakRepliesCombo.Items)
        {
            if (item is ComboBoxItem { Content: string text } &&
                string.Equals(text, normalized, StringComparison.OrdinalIgnoreCase))
            {
                SpeakRepliesCombo.SelectedItem = item;
                return;
            }
        }

        if (SpeakRepliesCombo.Items.Count > 0)
        {
            SpeakRepliesCombo.SelectedIndex = 0;
        }
    }

    private string SelectedSpeakReplies()
    {
        return SpeakRepliesCombo.SelectedItem is ComboBoxItem { Content: string text }
            ? text
            : SpeakRepliesMode.WhenSpokenTo;
    }

    private bool HasSavedKey(string provider)
    {
        try
        {
            return _secretStore.TryRead(provider, out var key) &&
                   !string.IsNullOrWhiteSpace(key);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide key read failed: {ex.GetType().Name}");
            return false;
        }
    }

    private static string? ReadEnteredKey(PasswordBox box)
    {
        var value = box.Password;
        if (string.IsNullOrWhiteSpace(value) ||
            value.All(character => character == '\u2022'))
        {
            return null;
        }

        return value.Trim();
    }

    private void GeminiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        UpdateReadiness();
    }

    private void GroqKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        UpdateReadiness();
    }

    /// <summary>
    /// Pure readiness policy for the setup guide: both Gemini and Groq keys
    /// are required before setup can finish.
    /// </summary>
    public static StartGuideReadiness ComputeReadiness(
        bool geminiSaved,
        bool geminiEntered,
        bool groqSaved,
        bool groqEntered)
    {
        var geminiReady = geminiSaved || geminiEntered;
        var groqReady = groqSaved || groqEntered;
        if (!geminiReady)
        {
            return new StartGuideReadiness(
                IsReady: false,
                GeminiMissing: true,
                GroqMissing: !groqReady,
                FooterText: "\u25CB Add your Gemini key in AI & Keys to continue");
        }

        if (!groqReady)
        {
            return new StartGuideReadiness(
                IsReady: false,
                GeminiMissing: false,
                GroqMissing: true,
                FooterText: "\u25CB Add your Groq key in AI & Keys to continue");
        }

        return new StartGuideReadiness(
            IsReady: true,
            GeminiMissing: false,
            GroqMissing: false,
            FooterText: "\u25CF Ready \u2014 Gemini & Groq keys ready");
    }

    /// <summary>
    /// Keeps the footer readiness pill and the sidebar AI indicator in sync
    /// with the credential vault and whatever keys are currently typed.
    /// </summary>
    private void UpdateReadiness()
    {
        if (FooterReadyText is null || GeminiKeyBox is null || GroqKeyBox is null)
        {
            return;
        }

        var readiness = ComputeReadiness(
            HasSavedKey(AiProviderCatalog.Gemini),
            ReadEnteredKey(GeminiKeyBox) is not null,
            HasSavedKey(AiProviderCatalog.Groq),
            ReadEnteredKey(GroqKeyBox) is not null);
        FooterReadyText.Text = readiness.FooterText;

        if (readiness.IsReady && SuccessBrushProbe.Background is Brush success)
        {
            FooterReadyText.Foreground = success;
        }
        else if (SecondaryBrushProbe.Background is Brush secondary)
        {
            FooterReadyText.Foreground = secondary;
        }

        if (NavAiStatusGlyph is not null)
        {
            NavAiStatusGlyph.Visibility = readiness.IsReady
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void GeminiGetKey_Click(object sender, RoutedEventArgs e)
    {
        OpenExternalUrl("https://aistudio.google.com/app/apikey");
    }

    private void GroqGetKey_Click(object sender, RoutedEventArgs e)
    {
        OpenExternalUrl("https://console.groq.com/keys");
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide link open failed: {ex.GetType().Name}");
        }
    }

    private async void GeminiTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_testing)
        {
            return;
        }

        await TestConnectionAsync(
                AiProviderCatalog.Gemini,
                GeminiKeyBox,
                GeminiTestButton,
                GeminiTestStatusText)
            .ConfigureAwait(true);
    }

    private async void GroqTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_testing)
        {
            return;
        }

        await TestConnectionAsync(
                AiProviderCatalog.Groq,
                GroqKeyBox,
                GroqTestButton,
                GroqTestStatusText)
            .ConfigureAwait(true);
    }

    private async Task TestConnectionAsync(
        string provider,
        PasswordBox keyBox,
        Button testButton,
        TextBlock statusText)
    {
        var entered = ReadEnteredKey(keyBox);
        if (entered is null && !HasSavedKey(provider))
        {
            SetStatus(statusText, "Enter an API key first.", success: false);
            return;
        }

        var handler = _testConnection;
        if (handler is null)
        {
            SetStatus(statusText, "Couldn't connect. Check the key/provider.", success: false);
            return;
        }

        _testing = true;
        testButton.IsEnabled = false;
        SetStatus(statusText, "Testing\u2026", success: null);
        try
        {
            var model = _settingsStore.Settings.GetModelId(provider);
            var result = await handler(provider, model, entered ?? string.Empty);
            var ok = result?.Success == true;
            var message = ok
                ? "Connected."
                : string.IsNullOrWhiteSpace(result?.Message)
                    ? "Couldn't connect. Check the key/provider."
                    : result.Message;
            SetStatus(statusText, message, success: ok);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide connection test failed: {ex.GetType().Name}");
            SetStatus(statusText, "Couldn't connect. Check the key/provider.", success: false);
        }
        finally
        {
            _testing = false;
            testButton.IsEnabled = true;
        }
    }

    private void SetStatus(TextBlock textBlock, string message, bool? success)
    {
        if (ReferenceEquals(textBlock, GeminiTestStatusText))
        {
            _geminiStatus = message;
            _geminiStatusSuccess = success;
        }
        else if (ReferenceEquals(textBlock, GroqTestStatusText))
        {
            _groqStatus = message;
            _groqStatusSuccess = success;
        }

        ApplyStatus(textBlock, message, success);
    }

    private void ApplyStatus(TextBlock? textBlock, string message, bool? success)
    {
        if (textBlock is null)
        {
            return;
        }

        textBlock.Text = message;
        var probe = success switch
        {
            true => SuccessBrushProbe,
            false => ErrorBrushProbe,
            _ => SecondaryBrushProbe
        };
        if (probe.Background is Brush brush)
        {
            textBlock.Foreground = brush;
        }
    }

    private void FinishSetupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_finishing)
        {
            return;
        }

        var settings = _settingsStore.Settings;
        var newGemini = ReadEnteredKey(GeminiKeyBox);
        if (newGemini is null && !HasSavedKey(AiProviderCatalog.Gemini))
        {
            SetFooterStatus("Add a Gemini API key to finish setup.", error: true);
            NavAiKeys.IsChecked = true;
            GeminiKeyBox.Focus(FocusState.Programmatic);
            return;
        }

        var newGroq = ReadEnteredKey(GroqKeyBox);
        if (newGroq is null && !HasSavedKey(AiProviderCatalog.Groq))
        {
            SetFooterStatus("Add a Groq API key to finish setup.", error: true);
            NavAiKeys.IsChecked = true;
            GroqKeyBox.Focus(FocusState.Programmatic);
            return;
        }

        if (newGemini is not null &&
            newGemini.StartsWith("gsk_", StringComparison.OrdinalIgnoreCase))
        {
            SetFooterStatus(
                "That looks like a Groq key (gsk_...), not a Gemini key (AIza...).",
                error: true);
            NavAiKeys.IsChecked = true;
            GeminiKeyBox.Focus(FocusState.Programmatic);
            return;
        }

        if (newGroq is not null &&
            newGroq.StartsWith("AIza", StringComparison.OrdinalIgnoreCase))
        {
            SetFooterStatus(
                "That looks like a Gemini key (AIza...), not a Groq key (gsk_...).",
                error: true);
            NavAiKeys.IsChecked = true;
            GroqKeyBox.Focus(FocusState.Programmatic);
            return;
        }

        var requestedOpenAtLogin = OpenAtLoginToggle.IsOn;
        var appliedOpenAtLogin = HudOutcome.ApplyOpenAtLogin(
            _startupRegistration,
            requestedOpenAtLogin,
            settings.OpenAtLogin,
            out var startupError);
        if (appliedOpenAtLogin != requestedOpenAtLogin)
        {
            SetFooterStatus(
                startupError ?? "Couldn't update Windows startup.",
                error: true);
            return;
        }

        _finishing = true;
        try
        {
            if (newGemini is not null)
            {
                _secretStore.Save(AiProviderCatalog.Gemini, newGemini);
            }

            if (newGroq is not null)
            {
                _secretStore.Save(AiProviderCatalog.Groq, newGroq);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide key save failed: {ex.GetType().Name}");
            _finishing = false;
            SetFooterStatus("Couldn't save the API key in Credential Manager.", error: true);
            return;
        }

        settings.HasCompletedStartGuide = true;
        settings.VoiceEnabled = VoiceModeToggle.IsOn;
        settings.SpeakReplies = SpeakRepliesMode.Normalize(SelectedSpeakReplies());
        settings.OpenAtLogin = appliedOpenAtLogin;
        try
        {
            _settingsStore.Save(settings);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide settings save failed: {ex.GetType().Name}");
            _finishing = false;
            SetFooterStatus("Couldn't save your settings. Try again.", error: true);
            return;
        }

        _finishing = false;
        Close();
        _onFinished?.Invoke();
    }

    private void SetFooterStatus(string message, bool error)
    {
        _footerStatus = message ?? string.Empty;
        _footerStatusError = error;
        ApplyFooterStatus();
    }

    private void ApplyFooterStatus()
    {
        if (FooterStatusText is null)
        {
            return;
        }

        FooterStatusText.Text = _footerStatus;
        var probe = _footerStatusError ? ErrorBrushProbe : SecondaryBrushProbe;
        if (probe.Background is Brush brush)
        {
            FooterStatusText.Foreground = brush;
        }
    }

    // ----- Navigation -----

    private void NavButton_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string section })
        {
            ShowSection(section);
        }
    }

    private void ShowSection(string section)
    {
        _activeSection = section;
        if (WelcomeSection is null)
        {
            return;
        }

        WelcomeSection.Visibility = section == "welcome" ? Visibility.Visible : Visibility.Collapsed;
        AiKeysSection.Visibility = section == "ai" ? Visibility.Visible : Visibility.Collapsed;
        VoiceSection.Visibility = section == "voice" ? Visibility.Visible : Visibility.Collapsed;
        ShortcutsSection.Visibility = section == "shortcuts" ? Visibility.Visible : Visibility.Collapsed;

        switch (section)
        {
            case "ai":
                SectionTitleText.Text = "AI & Keys";
                SectionSubtitleText.Text =
                    "Keys are stored in Windows Credential Manager - never in a settings file.";
                break;
            case "voice":
                SectionTitleText.Text = "Voice & Appearance";
                SectionSubtitleText.Text = "Choose how SplashDown looks, listens and speaks.";
                break;
            case "shortcuts":
                SectionTitleText.Text = "Shortcuts & Startup";
                SectionSubtitleText.Text = "Your current hotkeys and what launches with Windows.";
                break;
            default:
                SectionTitleText.Text = "Welcome";
                SectionSubtitleText.Text = "A quick tour before you dive in.";
                break;
        }

        ApplyFooterHierarchy(section);
    }

    private void ApplyFooterHierarchy(string section)
    {
        var footer = StartGuideFooterStateMachine.ForSection(section);
        if (NextButton is not null)
        {
            NextButton.Visibility = footer.ShowNext ? Visibility.Visible : Visibility.Collapsed;
            if (RootGrid.Resources[footer.NextIsPrimary
                    ? "HudAccentButtonStyle"
                    : "HudGhostButtonStyle"] is Style nextStyle)
            {
                NextButton.Style = nextStyle;
            }
        }

        if (FinishSetupButton is not null &&
            RootGrid.Resources[footer.FinishIsPrimary
                ? "HudAccentButtonStyle"
                : "HudGhostButtonStyle"] is Style finishStyle)
        {
            FinishSetupButton.Style = finishStyle;
        }
    }

    private void NextButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_activeSection)
        {
            case "welcome":
                NavAiKeys.IsChecked = true;
                break;
            case "ai":
                NavVoice.IsChecked = true;
                break;
            case "voice":
                NavShortcuts.IsChecked = true;
                break;
            default:
                NavWelcome.IsChecked = true;
                break;
        }
    }

    // ----- Theme -----

    private void ThemeSegment_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { Tag: string theme })
        {
            return;
        }

        ApplyThemeToWindow(theme, persist: true, notifyHud: true);
    }

    private void ApplyThemeToWindow(string? theme, bool persist, bool notifyHud)
    {
        var normalized = SettingsStore.NormalizeTheme(theme);
        RootGrid.RequestedTheme = SettingsStore.ToElementTheme(normalized);
        SelectThemeOption(normalized);
        UpdateTitleBarColors();

        var settings = _settingsStore.Settings;
        if (!string.Equals(settings.Theme, normalized, StringComparison.Ordinal))
        {
            settings.Theme = normalized;
            if (persist)
            {
                try
                {
                    _settingsStore.Save(settings);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"SplashDown guide theme save failed: {ex.GetType().Name}");
                    SetFooterStatus("Couldn't save your theme choice.", error: true);
                }
            }
        }

        if (notifyHud)
        {
            _onThemeChanged?.Invoke(normalized);
        }
    }

    private void SelectThemeOption(string normalized)
    {
        var wasLoading = _loading;
        _loading = true;
        try
        {
            ThemeSystemOption.IsChecked = normalized == SettingsStore.ThemeSystem;
            ThemeLightOption.IsChecked = normalized == SettingsStore.ThemeLight;
            ThemeDarkOption.IsChecked = normalized == SettingsStore.ThemeDark;
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private bool IsDarkTheme()
    {
        var requested = RootGrid.RequestedTheme;
        if (requested == ElementTheme.Dark)
        {
            return true;
        }

        if (requested == ElementTheme.Light)
        {
            return false;
        }

        return Application.Current.RequestedTheme == ApplicationTheme.Dark;
    }

    private void UpdateTitleBarColors()
    {
        try
        {
            var titleBar = AppWindow.TitleBar;
            var dark = IsDarkTheme();
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            titleBar.ButtonInactiveForegroundColor = dark
                ? Color.FromArgb(255, 160, 160, 160)
                : Color.FromArgb(255, 96, 96, 96);
            titleBar.ButtonHoverBackgroundColor = dark
                ? Color.FromArgb(36, 255, 255, 255)
                : Color.FromArgb(20, 0, 0, 0);
            titleBar.ButtonHoverForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            titleBar.ButtonPressedBackgroundColor = dark
                ? Color.FromArgb(64, 255, 255, 255)
                : Color.FromArgb(36, 0, 0, 0);
            titleBar.ButtonPressedForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown guide titlebar colors failed: {ex.GetType().Name}");
        }
    }

    private void OnRootGridActualThemeChanged(FrameworkElement sender, object args)
    {
        RefreshThemeDependentVisuals();
        DispatcherQueue.TryEnqueue(RefreshThemeDependentVisuals);
    }

    private void RefreshThemeDependentVisuals()
    {
        if (_closed)
        {
            return;
        }

        UpdateTitleBarColors();
        RenderShortcutKeycaps();
        ApplyStatus(GeminiTestStatusText, _geminiStatus, _geminiStatusSuccess);
        ApplyStatus(GroqTestStatusText, _groqStatus, _groqStatusSuccess);
        ApplyFooterStatus();
        UpdateReadiness();
    }

    // ----- Shortcut keycaps -----

    private void RenderShortcutKeycaps()
    {
        if (SummonShortcutKeycaps is null)
        {
            return;
        }

        var settings = _settingsStore.Settings;
        RenderKeycaps(SummonShortcutKeycaps, settings.Shortcut, "Ctrl+Alt+Space");
        RenderKeycaps(VoiceShortcutKeycaps, settings.VoiceShortcut, "Ctrl+Alt+V");
        RenderCancelKeycaps();
    }

    private void RenderKeycaps(StackPanel host, string? shortcut, string fallback)
    {
        host.Children.Clear();
        var text = string.IsNullOrWhiteSpace(shortcut) ? fallback : shortcut!;
        var keys = text.Split(
            '+',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < keys.Length; i++)
        {
            if (i > 0)
            {
                host.Children.Add(CreateKeycapSeparator("+"));
            }

            host.Children.Add(CreateKeycap(keys[i]));
        }
    }

    private void RenderCancelKeycaps()
    {
        if (CancelShortcutKeycaps is null)
        {
            return;
        }

        CancelShortcutKeycaps.Children.Clear();
        CancelShortcutKeycaps.Children.Add(CreateKeycap("Esc"));
        CancelShortcutKeycaps.Children.Add(CreateKeycapSeparator("/"));
        CancelShortcutKeycaps.Children.Add(CreateKeycap("\u00D7"));
    }

    private Border CreateKeycap(string label)
    {
        var text = new TextBlock
        {
            Text = label,
            FontFamily = new FontFamily("Segoe UI Variable"),
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (PrimaryBrushProbe.Background is Brush primary)
        {
            text.Foreground = primary;
        }

        var cap = new Border
        {
            MinWidth = 26,
            Padding = new Thickness(8, 3, 8, 3),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = text
        };
        if (HairlineBrushProbe.Background is Brush hairline)
        {
            cap.BorderBrush = hairline;
        }

        return cap;
    }

    private TextBlock CreateKeycapSeparator(string separator)
    {
        var text = new TextBlock
        {
            Text = separator,
            FontFamily = new FontFamily("Segoe UI Variable"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0)
        };
        if (SecondaryBrushProbe.Background is Brush secondary)
        {
            text.Foreground = secondary;
        }

        return text;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        AppWindow.Changed -= OnAppWindowChanged;
        RootGrid.ActualThemeChanged -= OnRootGridActualThemeChanged;
        Closed -= OnWindowClosed;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}

/// <summary>
/// Pure readiness state for the setup guide footer.
/// </summary>
public readonly record struct StartGuideReadiness(
    bool IsReady,
    bool GeminiMissing,
    bool GroqMissing,
    string FooterText);

/// <summary>
/// Pure footer button hierarchy for the setup guide. Tabs 1-3 make Next the
/// single primary accent action while Finish &amp; Launch stays a subtle
/// secondary button; the final Shortcuts &amp; Startup tab hides Next and
/// promotes Finish &amp; Launch to primary.
/// </summary>
public readonly record struct StartGuideFooterState(
    bool IsLastTab,
    bool ShowNext,
    bool NextIsPrimary,
    bool FinishIsPrimary);

public static class StartGuideFooterStateMachine
{
    public const string FinalSection = "shortcuts";

    public static bool IsLastTab(string? section)
    {
        return string.Equals(section?.Trim(), FinalSection, StringComparison.OrdinalIgnoreCase);
    }

    public static StartGuideFooterState ForSection(string? section)
    {
        var isLast = IsLastTab(section);
        return new StartGuideFooterState(
            IsLastTab: isLast,
            ShowNext: !isLast,
            NextIsPrimary: !isLast,
            FinishIsPrimary: isLast);
    }
}
