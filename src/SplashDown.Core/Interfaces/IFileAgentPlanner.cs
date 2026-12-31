namespace SplashDown.Core.Interfaces;

/// <summary>Plan returned by a file-agent planner.</summary>
public sealed record FileAgentPlan(
    bool Done,
    string Summary,
    IReadOnlyList<FileAgentOperation> Operations);

/// <summary>Single operation in a file-agent plan.</summary>
public sealed record FileAgentOperation(
    string Op,
    string Path,
    string Destination,
    string NewName,
    string Find,
    string Replace,
    string Content,
    bool Overwrite);

/// <summary>Planner interface for the file-agent specialist.</summary>
public interface IFileAgentPlanner
{
    Task<FileAgentPlan?> PlanAsync(string task, string context, CancellationToken ct = default);
}