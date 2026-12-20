namespace SplashDown.Core.Models;

public record UIElement
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ControlType { get; init; } = string.Empty;
    public required BoundingBox BoundingBox { get; init; }
}
