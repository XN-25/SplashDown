namespace SplashDown.Cloud;

public sealed class GeminiSettings
{
    public string Endpoint { get; init; } = "https://generativelanguage.googleapis.com/v1beta/models";
    public string Model { get; init; } = "gemini-3.8-flash";
}
