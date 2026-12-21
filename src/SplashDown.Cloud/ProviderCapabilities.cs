namespace SplashDown.Cloud;

/// <summary>
/// Declares what a planner provider can accept. Capabilities are the single
/// authority for gating inputs (for example, video is only sent to providers
/// that declare <see cref="SupportsVideo"/>).
/// </summary>
public sealed record ProviderCapabilities(
    bool SupportsImages,
    bool SupportsVideo,
    bool SupportsLiveAudio,
    bool SupportsStructuredOutput,
    bool SupportsToolCalling,
    bool SupportsThinking = false);
