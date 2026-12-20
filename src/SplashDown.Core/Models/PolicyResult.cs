namespace SplashDown.Core.Models;

public enum PolicyDecision
{
    Allowed,
    Blocked,
    NeedsConfirmation
}

public record PolicyResult
{
    public PolicyDecision Decision { get; init; }
    public string Reason { get; init; } = string.Empty;
}
