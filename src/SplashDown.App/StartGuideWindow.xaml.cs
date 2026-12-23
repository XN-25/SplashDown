using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SplashDown.Cloud;
using SplashDown.Orchestration;
using Windows.Graphics;

namespace SplashDown.App;

/// <summary>
/// Dedicated first-run setup window: saves provider keys to the credential
/// vault, records voice/startup preferences and marks the guide complete.
/// </summary>
public sealed partial class StartGuideWindow : Window
{
    private const double SetupWidth = 700;
    private const double SetupHeight = 580;
    private const double BaseDpi = 96.0;

    private static readonly string SavedKeyMask = new string('\u2022', 8);

    private readonly SettingsStore _settingsStore;
    private readonly IProviderSecretStore _secretStore;
    private readonly IStartupRegistration _startupRegistration;
    private readonly Func<string, string, string?, Task<AiTestResult>>? _testConnection;
    private readonly Action? _onFinished;

    private bool _loading = true;
    private bool _testing;
    private bool _finishing;

    public StartGuideWindow(
        SettingsStore settingsStore,
        IProviderSecretStore secretStore,
        IStartupRegistration startupRegistration,
        Func<string, string, string?, Task<AiTestResult>>? testConnection = null,
        Action? onFinished = null)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _startupRegistration = startupRegistration ??
                               throw new ArgumentNullException(nameof(startupRegistration));
        _testConnection = testConnection;
        _onFinished = onFinished;

        InitializeComponent();
        ConfigureWindow();
        InitializeUi();
        GeminiKeyBox.PasswordChanged += GeminiKeyBox_PasswordChanged;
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
        }

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var scale = GetDpiForWindow(hwnd) / BaseDpi;
            if (scale <= 0)
            {
                scale = 1.0;
            }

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
    }

    private void InitializeUi()
    {
        _loading = true;
        try
        {
            var settings = _settingsStore.Settings;
            VoiceModeToggle.IsOn = settings.VoiceEnabled;
            SelectSpeakReplies(settings.SpeakReplies);
            SummonShortcutValueText.Text = string.IsNullOrWhiteSpace(settings.Shortcut)
                ? "Ctrl+Alt+Space"
                : settings.Shortcut;
            VoiceShortcutValueText.Text = string.IsNullOrWhiteSpace(settings.VoiceShortcut)
                ? "Ctrl+Alt+V"
                : settings.VoiceShortcut;
            OpenAtLoginToggle.IsOn = _startupRegistration.IsEnabled() || settings.OpenAtLogin;

            if (HasSavedKey(AiProviderCatalog.Gemini))
            {
                GeminiKeyBox.Password = SavedKeyMask;
            }

            if (HasSavedKey(AiProviderCatalog.Groq))
            {
                GroqKeyBox.Password = SavedKeyMask;
            }
        }
        finally
        {
            _loading = false;
        }

        UpdateFinishButtonLabel();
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

        UpdateFinishButtonLabel();
    }

    private void UpdateFinishButtonLabel()
    {
        if (FinishSetupButton is null || GeminiKeyBox is null)
        {
            return;
        }

        var ready = HasSavedKey(AiProviderCatalog.Gemini) || ReadEnteredKey(GeminiKeyBox) is not null;
        FinishSetupButton.Content = ready ? "Finish Setup" : "Get Started";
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
            GeminiKeyBox.Focus(FocusState.Programmatic);
            return;
        }

        var newGroq = ReadEnteredKey(GroqKeyBox);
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
        FooterStatusText.Text = message;
        var probe = error ? ErrorBrushProbe : SecondaryBrushProbe;
        if (probe.Background is Brush brush)
        {
            FooterStatusText.Foreground = brush;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
