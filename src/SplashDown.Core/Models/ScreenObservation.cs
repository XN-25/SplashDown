namespace SplashDown.Core.Models;

public enum ScreenStatus
{
    Settled,
    Loading,
    NoChange,
    Unstable,
    Timeout
}

public record ScreenObservation
{
    public ScreenStatus Status { get; init; }
    public int ElapsedMs { get; init; }
    public string Note { get; init; } = string.Empty;
}
