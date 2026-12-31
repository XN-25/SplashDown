namespace SplashDown.Core.Interfaces;

/// <summary>Result of running a file-agent task.</summary>
public sealed record FileAgentResult(
    bool Ok,
    string Summary,
    IReadOnlyList<string> Executed,
    IReadOnlyList<string> OpenedPaths,
    string? Error);

/// <summary>Sequential file/folder/plain-text specialist.</summary>
public interface IFileAgent
{
    Task<FileAgentResult> RunAsync(string task, CancellationToken ct = default);
}