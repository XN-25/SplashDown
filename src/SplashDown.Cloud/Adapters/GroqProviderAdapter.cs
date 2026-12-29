using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Direct Groq adapter (OpenAI-compatible endpoint). <c>qwen/qwen3.8-27b</c>
/// is the Groq default and supports vision (one screenshot, reasoning_effort
/// none by default and low on retries); <c>openai/gpt-oss-120b</c> remains
/// strictly text-only.
/// </summary>
public sealed class GroqProviderAdapter : OpenAiCompatibleAdapterBase
{
    private const string QwenVisionModel = "qwen/qwen3.8-27b";
    private const string TextOnlyModel = "openai/gpt-oss-120b";

    private readonly string _model;

    public GroqProviderAdapter(
        ICloudTransport transport,
        ProviderEndpoint? endpoint = null,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null)
        : base(
            "groq",
            CapabilitiesFor(ResolveEndpoint(endpoint).Model),
            transport,
            ResolveEndpoint(endpoint),
            secretStore,
            runLog)
    {
        _model = ResolveEndpoint(endpoint).Model;
    }

    private static ProviderEndpoint ResolveEndpoint(ProviderEndpoint? endpoint)
    {
        return endpoint ?? ProviderConfig.Default.Get("groq");
    }

    private bool IsQwen => string.Equals(_model, QwenVisionModel, StringComparison.OrdinalIgnoreCase);

    protected override int MaxScreenshots => IsQwen ? 1 : base.MaxScreenshots;

    protected override void AddExtraRequestFields(
        IDictionary<string, object> body,
        PlannerRequest request)
    {
        // Groq rejects tools/tool_choice combined with json_schema
        // response_format ("json mode cannot be combined with tool/function
        // calling"); send pure structured output instead.
        body.Remove("tools");
        body.Remove("tool_choice");
        body["max_tokens"] = 512;
        if (IsQwen)
        {
            body["reasoning_effort"] = request.EnableThinking ? "low" : "none";
        }
    }

    private static ProviderCapabilities CapabilitiesFor(string? model)
    {
        var supportsImages =
            !string.Equals(model, TextOnlyModel, StringComparison.OrdinalIgnoreCase);
        return new ProviderCapabilities(
            SupportsImages: supportsImages,
            SupportsVideo: false,
            SupportsLiveAudio: false,
            SupportsStructuredOutput: true,
            SupportsToolCalling: true);
    }
}
