using SplashDown.Cloud;

namespace SplashDown.Orchestration;

/// <summary>
/// Orchestration-layer run log contract. Extends the cloud sink so the same
/// append-only diagnostics instance can be injected into the orchestrator,
/// provider router, adapters and bootstrapper. Implementations must never
/// write API key material.
/// </summary>
public interface IRunLog : IRunLogSink
{
    /// <summary>
    /// Clears the sticky last-error summary at the start of a new prompt
    /// without erasing the append-only run log.
    /// </summary>
    void ClearLastError()
    {
    }
}
