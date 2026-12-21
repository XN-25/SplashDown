using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// OpenRouter gateway adapter. Never sends video; screenshots travel as image
/// parts and the plan is requested through a declared function/JSON schema.
/// </summary>
public sealed class OpenRouterProviderAdapter : OpenAiCompatibleAdapterBase
{
    private static readonly ProviderCapabilities CapabilitySet = new(
        SupportsImages: true,
        SupportsVideo: false,
        SupportsLiveAudio: false,
        SupportsStructuredOutput: true,
        SupportsToolCalling: true);

    public OpenRouterProviderAdapter(
        ICloudTransport transport,
        ProviderEndpoint? endpoint = null,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null)
        : base(
            "openrouter",
            CapabilitySet,
            transport,
            endpoint ?? ProviderConfig.Default.Get("openrouter"),
            secretStore,
            runLog)
    {
    }
}
