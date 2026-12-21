using System.Diagnostics;
using Microsoft.UI.Xaml;
using SplashDown.Orchestration;

namespace SplashDown.App;

public partial class App : Application
{
    private HudWindow? _window;
    private IOrchestrator? _orchestrator;
    private CancellationTokenSource? _orchestratorCts;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new HudWindow();
        _window.Closed += OnWindowClosed;
        _window.ShowWithoutActivation();

        try
        {
            _orchestrator = OrchestratorBootstrapper.Boot(_window);
            _orchestrator.StatusChanged += OnOrchestratorStatusChanged;
            _orchestratorCts = new CancellationTokenSource();
            _ = _orchestrator.StartAsync(_orchestratorCts.Token);
        }
        catch (Exception ex)
        {
            // Startup failures must leave the pill visible and responsive, with
            // friendly copy only (details stay in the local debug log).
            Debug.WriteLine($"SplashDown startup failed: {ex}");
            _window.SetStatus("Something went wrong starting SplashDown.", HudStatusColors.Error);
        }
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
            window.Closed -= OnWindowClosed;
        }
    }
}
