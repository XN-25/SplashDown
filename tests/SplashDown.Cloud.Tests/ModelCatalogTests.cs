using SplashDown.Cloud;

namespace SplashDown.Cloud.Tests;

public class ModelCatalogTests
{
    [Fact]
    public void Gemini_Models_AreFreeOnly_AndDefaultIsFirst()
    {
        var models = ModelCatalog.ModelsFor("gemini");

        Assert.Equal(
            ["gemini-3.8-flash", "gemini-3.5-flash-lite", "gemma-4-31b-it"],
            models);
        Assert.Equal("gemini-3.8-flash", ModelCatalog.DefaultModel("gemini"));
        Assert.Equal(3, models.Count);
    }

    [Theory]
    [InlineData("groq", "qwen/qwen3.8-27b")]
    public void EveryProvider_HasFreeModels_AndDefaultIsFirst(string providerId, string expectedDefault)
    {
        var models = ModelCatalog.ModelsFor(providerId);

        Assert.NotEmpty(models);
        Assert.Equal(expectedDefault, ModelCatalog.DefaultModel(providerId));
        Assert.Equal(expectedDefault, models[0]);
    }

    [Fact]
    public void Groq_Models_AreOrderedQwenFirstThenGptOss()
    {
        Assert.Equal(
            ["qwen/qwen3.8-27b", "openai/gpt-oss-120b"],
            ModelCatalog.ModelsFor("groq"));
        Assert.Equal("qwen/qwen3.8-27b", ModelCatalog.DefaultModel("groq"));
    }

    [Fact]
    public void Catalog_ContainsNoKnownPaidIds()
    {
        var all = ModelCatalog.ProviderIds
            .SelectMany(ModelCatalog.ModelsFor)
            .ToList();

        Assert.DoesNotContain("gemini-4-carbon", all);
        Assert.DoesNotContain("gemini-4-neon", all);
        Assert.DoesNotContain("gemini-4-hydrogen", all);
        Assert.DoesNotContain("gemini-helium", all);
        Assert.DoesNotContain("google/gemini-helium", all);
        Assert.DoesNotContain("nvidia/nemotron-3.5-super-vl", all);
        Assert.DoesNotContain("deepseek/deepseek-v4.1-flash", all);
    }

    [Fact]
    public void ProviderIds_AreExactlyGeminiAndGroq()
    {
        Assert.Equal(["gemini", "groq"], ModelCatalog.ProviderIds);
        Assert.Empty(ModelCatalog.ModelsFor("openrouter"));
        Assert.Empty(ModelCatalog.ModelsFor("nemotron"));
        Assert.Empty(ModelCatalog.ModelsFor("free-auto"));
    }

    [Fact]
    public void ThinkingLevels_HaveStableOrder()
    {
        Assert.Equal(
            ["minimal", "low", "medium", "high", "xhigh"],
            ModelCatalog.ThinkingLevels);
        Assert.Equal("medium", ModelCatalog.DefaultThinkingLevel);
    }

    [Fact]
    public void SupportsThinking_IsGeminiOnly()
    {
        Assert.True(ModelCatalog.SupportsThinking("gemini"));
        Assert.False(ModelCatalog.SupportsThinking("groq"));
        Assert.False(ModelCatalog.SupportsThinking(null));
    }

    [Theory]
    [InlineData(null, "medium")]
    [InlineData("", "medium")]
    [InlineData("HIGH", "high")]
    [InlineData("xhigh", "xhigh")]
    [InlineData("unknown", "medium")]
    public void NormalizeThinkingLevel_ClampsToKnownOrDefault(string? input, string expected)
    {
        Assert.Equal(expected, ModelCatalog.NormalizeThinkingLevel(input));
    }

    [Fact]
    public void UnknownProvider_HasNoModels()
    {
        Assert.Empty(ModelCatalog.ModelsFor("other"));
        Assert.Equal(string.Empty, ModelCatalog.DefaultModel("other"));
    }
}
