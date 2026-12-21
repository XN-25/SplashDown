using SplashDown.Orchestration;
using Windows.UI;

namespace SplashDown.App;

/// <summary>
/// Thin <see cref="IHud"/> implementation that bridges the orchestrator's HUD
/// boundary to the real WinUI pill. HUD events are forwarded to the
/// orchestrator through the auto-subscribed <see cref="IHud"/> events, while
/// orchestrator calls into the UI are marshalled to the window's dispatcher
/// because the loop runs on a background task.
/// </summary>
public sealed class HudOrchestratorAdapter : IHud
{
    private readonly HudWindow _window;

    public HudOrchestratorAdapter(HudWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.PromptSubmitted += OnWindowPromptSubmitted;
        _window.StopRequested += OnWindowStopRequested;
        _window.ConfirmationDecided += OnWindowConfirmationDecided;
        _window.SettingsRequested += OnWindowSettingsRequested;
    }

    public event Action<string>? PromptSubmitted;

    public event Action? StopRequested;

    public event Action<bool>? ConfirmationDecided;

    public event Action? SettingsRequested;

    public void ShowConfirmation(string description)
    {
        RunOnUiThread(() => _window.ShowConfirmation(description));
    }

    public void SetStatus(string text)
    {
        RunOnUiThread(() => _window.SetStatus(text ?? string.Empty, ResolveStatusColor(text)));
    }

    public void SetIdle(string text)
    {
        RunOnUiThread(() => _window.SetIdle(text ?? string.Empty, ResolveStatusColor(text)));
    }

    public void SetRunning(string step, double? progress = null)
    {
        RunOnUiThread(() => _window.SetRunning(step, progress));
    }

    public void SetProgress(double progress)
    {
        RunOnUiThread(() => _window.SetProgress(progress));
    }

    public void ShowResult(string text)
    {
        RunOnUiThread(() => _window.ShowResult(text ?? string.Empty));
    }

    private void OnWindowPromptSubmitted(string prompt) => PromptSubmitted?.Invoke(prompt);

    private void OnWindowStopRequested() => StopRequested?.Invoke();

    private void OnWindowConfirmationDecided(bool confirmed) => ConfirmationDecided?.Invoke(confirmed);

    private void OnWindowSettingsRequested() => SettingsRequested?.Invoke();

    private void RunOnUiThread(Action action)
    {
        try
        {
            var dispatcher = _window.DispatcherQueue;
            if (dispatcher is null || dispatcher.HasThreadAccess)
            {
                action();
                return;
            }

            _ = dispatcher.TryEnqueue(() =>
            {
                try
                {
                    action();
                }
                catch
                {
                    // UI errors during shutdown or layout churn must not crash the app.
                }
            });
        }
        catch
        {
            // Never let HUD failures break the orchestrator loop.
        }
    }

    private static Color ResolveStatusColor(string? text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 ||
            trimmed.StartsWith("Ready", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Done.", StringComparison.OrdinalIgnoreCase))
        {
            return HudStatusColors.Ready;
        }

        if (trimmed.Contains("can't", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("didn't work", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Stopped", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("error", StringComparison.OrdinalIgnoreCase))
        {
            return HudStatusColors.Error;
        }

        return HudStatusColors.Info;
    }
}
