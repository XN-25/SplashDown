using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using SplashDown.Cloud;
using SplashDown.Orchestration;

namespace SplashDown.App;

public partial class App : Application
{
    private HudWindow? _window;
    private StartGuideWindow? _guideWindow;
    private SettingsStore? _settingsStore;
    private CredentialVaultSecretStore? _secrets;
    private IStartupRegistration? _startupRegistration;
    private OrchestratorBootstrapper? _orchestrator;
    private CancellationTokenSource? _orchestratorCts;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var settingsStore = new SettingsStore();
        settingsStore.Load();

        var runLog = new FileRunLog();
        var secrets = new CredentialVaultSecretStore();
        var startupRegistration = new WindowsStartupRegistration();
        _settingsStore = settingsStore;
        _secrets = secrets;
        _startupRegistration = startupRegistration;

        _window = new HudWindow(startupRegistration);
        _window.InitializeRunLog(runLog);
        var hudHwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        runLog.Log(
            "start",
            $"screen={GetSystemMetrics(SmCxScreen)}x{GetSystemMetrics(SmCyScreen)} hwndDpi={GetDpiForWindow(hudHwnd)}");
        _window.InitializeSettings(settingsStore);
        _window.InitializeKeyPresence(provider =>
            secrets.TryRead(provider, out var key) && !string.IsNullOrWhiteSpace(key));
        _window.AiSaveRequested += OnAiSaveRequested;
        _window.TestConnectionRequested += OnTestConnectionRequested;
        _window.QuickStartGuideRequested += OnQuickStartGuideRequested;
        _window.Closed += OnWindowClosed;

        try
        {
            _orchestrator = OrchestratorBootstrapper.Boot(
                _window,
                settingsStore: settingsStore,
                secretStore: secrets,
                runLog: runLog);
            _orchestrator.StatusChanged += OnOrchestratorStatusChanged;
            _orchestratorCts = new CancellationTokenSource();
            _ = _orchestrator.StartAsync(_orchestratorCts.Token);
        }
        catch (Exception ex)
        {
            // Startup failures must leave the pill visible and responsive, with
            // friendly copy only (details stay in the local run log).
            runLog.LogException("startup", ex);
            Debug.WriteLine($"SplashDown startup failed: {ex}");
            _window.SetStatus("Something went wrong starting SplashDown.", HudStatusColors.Error);
        }

        var hasGeminiKey = secrets.TryRead(AiProviderCatalog.Gemini, out var geminiKey) &&
                           !string.IsNullOrWhiteSpace(geminiKey);
        if (!settingsStore.Settings.HasCompletedStartGuide || !hasGeminiKey)
        {
            ShowStartGuideWindow();
        }
        else
        {
            _window.ShowWithoutActivation();
        }
    }

    private void OnQuickStartGuideRequested()
    {
        ShowStartGuideWindow();
    }

    private void ShowStartGuideWindow()
    {
        var existing = _guideWindow;
        if (existing is not null)
        {
            existing.Activate();
            return;
        }

        var settingsStore = _settingsStore;
        var secrets = _secrets;
        var startupRegistration = _startupRegistration;
        if (settingsStore is null || secrets is null || startupRegistration is null)
        {
            _window?.ShowAndActivate();
            return;
        }

        _window?.HideForGuide();
        try
        {
            var guide = new StartGuideWindow(
                settingsStore,
                secrets,
                startupRegistration,
                OnTestConnectionRequested,
                () => _window?.ShowAndActivate(),
                theme => _window?.ApplyTheme(theme));
            _guideWindow = guide;
            guide.Closed += OnGuideWindowClosed;
            guide.Activate();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"SplashDown Start Guide failed to open: {ex.GetType().Name}");
            _window?.ShowAndActivate();
        }
    }

    private void OnGuideWindowClosed(object sender, WindowEventArgs args)
    {
        var guide = _guideWindow;
        _guideWindow = null;
        if (guide is not null)
        {
            guide.Closed -= OnGuideWindowClosed;
        }

        var window = _window;
        if (window is null)
        {
            return;
        }

        window.RefreshAfterSetup();

        // Make a newly entered key immediately usable by the running app.
        var orchestrator = _orchestrator;
        var settingsStore = _settingsStore;
        var secrets = _secrets;
        if (orchestrator is not null && settingsStore is not null && secrets is not null)
        {
            var settings = settingsStore.Settings;
            var provider = AiProviderCatalog.Normalize(settings.SelectedProvider);
            if (secrets.TryRead(provider, out var key) && !string.IsNullOrWhiteSpace(key))
            {
                try
                {
                    orchestrator.SaveAiSettings(
                        provider,
                        settings.GetModelId(provider),
                        null);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"SplashDown setup reload failed: {ex.GetType().Name}");
                }
            }
        }

        window.ShowAndActivate();
    }

    private AiSaveResult OnAiSaveRequested(
        string providerId,
        string modelId,
        string? apiKey,
        string? thinkingLevel,
        bool? allowCrossProviderFallback)
    {
        var orchestrator = _orchestrator;
        return orchestrator is null
            ? new AiSaveResult(false, false, "Couldn't save your settings. Try again.")
            : orchestrator.SaveAiSettings(
                providerId,
                modelId,
                apiKey,
                thinkingLevel,
                allowCrossProviderFallback);
    }

    private Task<AiTestResult> OnTestConnectionRequested(string providerId, string modelId, string? apiKey)
    {
        var orchestrator = _orchestrator;
        return orchestrator is null
            ? Task.FromResult(new AiTestResult(false, "Couldn't connect. Check the key/provider."))
            : orchestrator.TestConnectionAsync(providerId, modelId, apiKey);
    }

    private void OnOrchestratorStatusChanged(string message)
    {
        var window = _window;
        if (window is null || window.IsRunning)
        {
            // Running feedback is owned by the HUD running state; idle/terminal
            // statuses arrive through HudOrchestratorAdapter.SetIdle.
            return;
        }

        void Apply()
        {
            try
            {
                window.SetStatus(message, HudStatusColors.Info);
            }
            catch
            {
                // HUD may be closing.
            }
        }

        try
        {
            var dispatcher = window.DispatcherQueue;
            if (dispatcher is null || dispatcher.HasThreadAccess)
            {
                Apply();
            }
            else
            {
                _ = dispatcher.TryEnqueue(Apply);
            }
        }
        catch
        {
            // Never let status propagation crash the app.
        }
    }

    private async void OnWindowClosed(object sender, WindowEventArgs args)
    {
        var guide = _guideWindow;
        _guideWindow = null;
        if (guide is not null)
        {
            guide.Closed -= OnGuideWindowClosed;
            try
            {
                guide.Close();
            }
            catch
            {
                // Guide may already be closing.
            }
        }

        var cts = _orchestratorCts;
        _orchestratorCts = null;
        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Already disposed.
        }

        cts?.Dispose();

        var orchestrator = _orchestrator;
        _orchestrator = null;
        if (orchestrator is not null)
        {
            orchestrator.StatusChanged -= OnOrchestratorStatusChanged;
            try
            {
                await orchestrator.StopAsync();
            }
            catch
            {
                // App is exiting; nothing else to report to.
            }
        }

        var window = _window;
        _window = null;
        if (window is not null)
        {
            window.AiSaveRequested -= OnAiSaveRequested;
            window.TestConnectionRequested -= OnTestConnectionRequested;
            window.QuickStartGuideRequested -= OnQuickStartGuideRequested;
            window.Closed -= OnWindowClosed;
        }

        _settingsStore = null;
        _secrets = null;
        _startupRegistration = null;
    }

    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
