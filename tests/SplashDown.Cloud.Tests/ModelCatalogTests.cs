using SplashDown.Cloud;

namespace SplashDown.Cloud.Tests;

public class ModelCatalogTests
{
    [Fact]
    public void Gemini_Models_MatchCatalog_AndDefaultIsFirst()
    {
        var models = ModelCatalog.ModelsFor("gemini");

        Assert.Equal(
            [
                "gemini-helium",
                "gemini-4-carbon",
                "gemini-4-neon",
                "gemini-4-hydrogen",
                "gemini-3.8-flash",
                "gemini-3.5-flash-lite"
            ],
            models);
        Assert.Equal("gemini-helium", ModelCatalog.DefaultModel("gemini"));
    }

    [Theory]
    [InlineData("openrouter", "google/gemini-helium")]
    [InlineData("nemotron", "nvidia/nemotron-3.5-lightning")]
    public void EveryProvider_HasModels_AndDefaultIsFirst(string providerId, string expectedDefault)
    {
        var models = ModelCatalog.ModelsFor(providerId);

        Assert.NotEmpty(models);
        Assert.Equal(expectedDefault, ModelCatalog.DefaultModel(providerId));
        Assert.Equal(expectedDefault, models[0]);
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
        Assert.False(ModelCatalog.SupportsThinking("openrouter"));
        Assert.False(ModelCatalog.SupportsThinking("nemotron"));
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
