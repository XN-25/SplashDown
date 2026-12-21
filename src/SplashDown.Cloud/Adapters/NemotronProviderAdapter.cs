using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Direct NVIDIA Nemotron adapter (OpenAI-compatible endpoint). Never sends
/// video; screenshots travel as image parts.
/// </summary>
public sealed class NemotronProviderAdapter : OpenAiCompatibleAdapterBase
{
    private static readonly ProviderCapabilities CapabilitySet = new(
        SupportsImages: true,
        SupportsVideo: false,
        SupportsLiveAudio: false,
        SupportsStructuredOutput: true,
        SupportsToolCalling: true);

    public NemotronProviderAdapter(
        ICloudTransport transport,
        ProviderEndpoint? endpoint = null,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null)
        : base(
            "nemotron",
            CapabilitySet,
            transport,
            endpoint ?? ProviderConfig.Default.Get("nemotron"),
            secretStore,
            runLog)
    {
    }
}
