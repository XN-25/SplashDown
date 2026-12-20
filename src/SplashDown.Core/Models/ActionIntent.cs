namespace SplashDown.Core.Models;

public record ActionIntent
{
    public string ActionType { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public Dictionary<string, string> Parameters { get; init; } = new();
}
