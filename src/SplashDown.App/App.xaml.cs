using System.Diagnostics;
using Microsoft.UI.Xaml;
using SplashDown.Cloud;
using SplashDown.Orchestration;

namespace SplashDown.App;

public partial class App : Application
{
    private HudWindow? _window;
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

        _window = new HudWindow();
        _window.InitializeRunLog(runLog);
        _window.InitializeSettings(settingsStore);
        _window.InitializeKeyPresence(provider =>
            string.Equals(provider, AiProviderCatalog.FreeAuto, StringComparison.OrdinalIgnoreCase)
                ? AiProviderCatalog.All.Any(id =>
                    secrets.TryRead(id, out var anyKey) && !string.IsNullOrWhiteSpace(anyKey))
                : secrets.TryRead(provider, out var key) && !string.IsNullOrWhiteSpace(key));
        _window.AiSaveRequested += OnAiSaveRequested;
        _window.TestConnectionRequested += OnTestConnectionRequested;
        _window.Closed += OnWindowClosed;
        _window.ShowWithoutActivation();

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
            window.Closed -= OnWindowClosed;
        }
    }
}
