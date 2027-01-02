namespace SplashDown.Core.Interfaces;

/// <summary>One step in an App API sequence planned by the app agent.</summary>
public sealed record AppAgentStep(string Action, string Text);

/// <summary>Plan returned by the App API specialist for one task.</summary>
public sealed record AppAgentPlan(
    bool Done,
    string Summary,
    IReadOnlyList<AppAgentStep> Steps);

/// <summary>
/// Plans a short ordered sequence of cached App API actions for one task.
/// The caller executes the steps safely and sequentially.
/// </summary>
public interface IAppAgentPlanner
{
    Task<AppAgentPlan?> PlanAsync(
        string task,
        AppApiSpec spec,
        CancellationToken ct = default);
}
