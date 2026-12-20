namespace SplashDown.Core.Models;

public enum ActionStatus
{
    Success,
    Failed,
    NeedsConfirmation,
    Timeout
}

public record ActionReceipt
{
    public ActionStatus Status { get; init; }
    public string Message { get; init; } = string.Empty;
    public int ElapsedMs { get; init; }
}
