using SplashDown.Cloud;

namespace SplashDown.Cloud.Tests;

public class EndpointPairingTests
{
    [Theory]
    [InlineData("gemini", "gemini-3.8-flash", "https://generativelanguage.googleapis.com/v1beta/models")]
    [InlineData("gemini", "gemma-4-31b-it", "https://generativelanguage.googleapis.com/v1beta/models")]
    [InlineData("groq", "openai/gpt-oss-120b", "https://api.groq.com/openai/v1")]
    [InlineData("groq", "qwen/qwen3.8-27b", "https://api.groq.com/openai/v1")]
    public void ValidProviderModelHostPairs_AreAccepted(string provider, string model, string baseUrl)
    {
        EndpointPairing.Validate(provider, new ProviderEndpoint(provider, model, baseUrl));
    }

    [Fact]
    public void QwenModel_OnGeminiHost_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                EndpointPairing.QwenModel,
                "https://generativelanguage.googleapis.com/v1beta/models")));

        Assert.Contains("only be sent to provider 'groq'", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QwenModel_OnGroqHost_IsPairedAndVisionCapable()
    {
        var adapter = new Adapters.GroqProviderAdapter(
            new RecordingTransport(TestSupport.PlanJson),
            new ProviderEndpoint(
                "groq",
                EndpointPairing.QwenModel,
                "https://api.groq.com/openai/v1"),
            new FakeSecretStore("k"));

        Assert.True(adapter.Capabilities.SupportsImages);
        Assert.Equal("qwen/qwen3.8-27b", adapter.Model);
    }

    [Fact]
    public void GeminiModel_OnGroqHost_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint("gemini", "gemini-3.8-flash", "https://api.groq.com/openai/v1")));

        Assert.Contains("must use host", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GroqModel_OnGeminiHost_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                EndpointPairing.GroqModel,
                "https://generativelanguage.googleapis.com/v1beta/models")));

        Assert.Contains("only be sent to provider 'groq'", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GeminiHost_WithVendorSlug_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "gemini",
            new ProviderEndpoint(
                "gemini",
                "vendor/some-model:free",
                "https://generativelanguage.googleapis.com/v1beta/models")));

        Assert.Contains("vendor-prefixed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GeminiNativeId_OnGroq_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => EndpointPairing.Validate(
            "groq",
            new ProviderEndpoint("groq", "gemini-3.8-flash", "https://api.groq.com/openai/v1")));

        Assert.Contains("Gemini-native", ex.Message, StringComparison.OrdinalIgnoreCase);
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
    public void AdapterConstructor_EnforcesPairing()
    {
        Assert.Throws<ArgumentException>(() => new Adapters.GeminiProviderAdapter(
            new RecordingTransport(TestSupport.PlanJson),
            new ProviderEndpoint("gemini", "gemini-3.8-flash", "https://api.groq.com/openai/v1"),
            new FakeSecretStore("k")));

        Assert.Throws<ArgumentException>(() => new Adapters.GroqProviderAdapter(
            new RecordingTransport(TestSupport.PlanJson),
            new ProviderEndpoint("groq", "gemini-3.8-flash", "https://api.groq.com/openai/v1"),
            new FakeSecretStore("k")));
    }
}
