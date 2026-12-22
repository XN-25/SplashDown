using SplashDown.Cloud;

namespace SplashDown.Cloud.Tests;

public class EndpointPairingTests
{
    [Theory]
    [InlineData("gemini", "gemini-3.8-flash", "https://generativelanguage.googleapis.com/v1beta/models")]
    [InlineData("openrouter", "nvidia/nemotron-3.5-lightning:free", "https://openrouter.ai/api/v1")]
    [InlineData("nemotron", "nvidia/nemotron-3.5-lightning", "https://integrate.api.nvidia.com/v1")]
    [InlineData("groq", "openai/gpt-oss-120b", "https://api.groq.com/openai/v1")]
    public void ValidProviderModelHostPairs_AreAccepted(string provider, string model, string baseUrl)
    {
        EndpointPairing.Validate(provider, new ProviderEndpoint(provider, model, baseUrl));
    }

    [Fact]
    public void GroqModel_IsRejectedOnOtherProviders_AndGeminiNativeIdIsRejectedOnGroq()
    {
        Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "openrouter",
            new ProviderEndpoint(
                "openrouter",
                EndpointPairing.GroqModel,
                "https://openrouter.ai/api/v1")));

        Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "groq",
            new ProviderEndpoint("groq", "gemini-3.8-flash", "https://api.groq.com/openai/v1")));
    }

    [Fact]
    public void Hydrogen_IsRescueOnly_AndRequiresGeminiHost()
    {
        Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                EndpointPairing.HydrogenModel,
                "https://generativelanguage.googleapis.com/v1beta/models")));

        EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                EndpointPairing.HydrogenModel,
                "https://generativelanguage.googleapis.com/v1beta/models"),
            isRescueModel: true);

        Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                "gemini-3.8-flash",
                "https://generativelanguage.googleapis.com/v1beta/models"),
            isRescueModel: true));
    }

    [Fact]
    public void GeminiModel_OnOpenRouterHost_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint("gemini", "gemini-helium", "https://openrouter.ai/api/v1")));

        Assert.Contains("must use host", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OpenRouterHost_WithGeminiModelId_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "openrouter",
            new ProviderEndpoint("openrouter", "gemini-helium", "https://openrouter.ai/api/v1")));

        Assert.Contains("Gemini-native", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GeminiHost_WithOpenRouterSlug_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                "nvidia/nemotron-3.5-lightning:free",
                "https://generativelanguage.googleapis.com/v1beta/models")));

        Assert.Contains("OpenRouter slug", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Gemma4_NativeId_IsAcceptedOnGemini_AndRejectedOnOpenRouter()
    {
        EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                "gemma-4-31b-it",
                "https://generativelanguage.googleapis.com/v1beta/models"));

        Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                "google/gemma-4-31b-it:free",
                "https://generativelanguage.googleapis.com/v1beta/models")));

        EndpointPairing.Validate(
            "openrouter",
            new ProviderEndpoint(
                "openrouter",
                "google/gemma-4-31b-it:free",
                "https://openrouter.ai/api/v1"));

        Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "openrouter",
            new ProviderEndpoint(
                "openrouter",
                "gemma-4-31b-it",
                "https://openrouter.ai/api/v1")));
    }

    [Fact]
    public void AdapterConstructor_EnforcesPairing()
    {
        Assert.Throws<ArgumentException>(() => new Adapters.GeminiProviderAdapter(
            new RecordingTransport(TestSupport.PlanJson),
            new ProviderEndpoint("gemini", "gemini-helium", "https://openrouter.ai/api/v1"),
            new FakeSecretStore("k")));

        Assert.Throws<ArgumentException>(() => new Adapters.OpenRouterProviderAdapter(
            new RecordingTransport(TestSupport.PlanJson),
            new ProviderEndpoint("openrouter", "gemini-helium", "https://openrouter.ai/api/v1"),
            new FakeSecretStore("k")));
    }
}
