using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Direct Groq adapter (OpenAI-compatible endpoint) for
/// <c>openai/gpt-oss-120b</c>. This model is text-only: it declares
/// <c>SupportsImages = false</c>, so the router skips it when there is no
/// grounding and strips screenshots/video before calling it.
/// </summary>
public sealed class GroqProviderAdapter : OpenAiCompatibleAdapterBase
{
    private static readonly ProviderCapabilities CapabilitySet = new(
        SupportsImages: false,
        SupportsVideo: false,
        SupportsLiveAudio: false,
        SupportsStructuredOutput: true,
        SupportsToolCalling: true);

    public GroqProviderAdapter(
        ICloudTransport transport,
        ProviderEndpoint? endpoint = null,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null)
        : base(
            "groq",
            CapabilitySet,
            transport,
            endpoint ?? ProviderConfig.Default.Get("groq"),
            secretStore,
            runLog)
    {
    }
}
