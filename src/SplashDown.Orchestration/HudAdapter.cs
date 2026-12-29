using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.Orchestration;

/// <summary>
/// Minimal HUD boundary owned by the app shell. SplashDown.App implements this
/// on top of the real HUD window; tests use an in-memory fake.
/// </summary>
public interface IHud
{
    event Action<string>? PromptSubmitted;

    event Action? StopRequested;

    event Action<bool>? ConfirmationDecided;

    event Action? SettingsRequested;

    void ShowConfirmation(string description);

    void SetStatus(string text);

    void SetIdle(string text);

    void SetRunning(string step, double? progress = null);

    void SetProgress(double progress);

    /// <summary>
    /// Surfaces the planner/model response text as the HUD's last answer.
    /// </summary>
    void ShowResult(string text);
}

/// <summary>
/// Thin adapter that wraps an <see cref="IHud"/> so orchestrator calls into the
/// UI never throw back into the orchestration loop.
/// </summary>
public sealed class HudAdapter
{
    private readonly IHud _hud;

    public HudAdapter(IHud hud)
    {
        _hud = hud ?? throw new ArgumentNullException(nameof(hud));
    }

    public void ShowConfirmation(string description)
    {
        try
        {
            _hud.ShowConfirmation(description);
        }
        catch
        {
            // UI errors must not break orchestration.
        }
    }

    public void SetStatus(string text)
    {
        try
        {
            _hud.SetStatus(text);
        }
        catch
        {
            // UI errors must not break orchestration.
        }
    }

    public void SetIdle(string text)
    {
        try
        {
            _hud.SetIdle(text);
        }
        catch
        {
            // UI errors must not break orchestration.
        }
    }

    public void SetRunning(string step, double? progress = null)
    {
        try
        {
            _hud.SetRunning(step, progress);
        }
        catch
        {
            // UI errors must not break orchestration.
        }
    }

    public void SetProgress(double progress)
    {
        try
        {
            _hud.SetProgress(progress);
        }
        catch
        {
            // UI errors must not break orchestration.
        }
    }

    public void ShowResult(string text)
    {
        try
        {
            _hud.ShowResult(text ?? string.Empty);
        }
        catch
        {
            // UI errors must not break orchestration.
        }
    }
}

/// <summary>
/// Adapts the concrete Screen grounding service to the orchestrator's
/// element-only boundary while preserving per-window capture + merge.
/// </summary>
public sealed class ScreenGroundingServiceAdapter : IGroundingService
{
    private readonly GroundingService _groundingService;

    public ScreenGroundingServiceAdapter(GroundingService groundingService)
    {
        _groundingService = groundingService ?? throw new ArgumentNullException(nameof(groundingService));
    }

    public Task<IReadOnlyList<UIElement>> GroundAsync(CancellationToken ct = default)
    {
        return GroundAsync(ct, IntPtr.Zero);
    }

    public async Task<IReadOnlyList<UIElement>> GroundAsync(
        CancellationToken ct,
        IntPtr preferredHwnd)
    {
        var (_, elements) = await _groundingService
            .GroundAsync(ct, preferredHwnd)
            .ConfigureAwait(false);
        return elements;
    }
}
