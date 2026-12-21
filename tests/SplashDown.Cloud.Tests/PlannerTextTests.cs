using SplashDown.Cloud;

namespace SplashDown.Cloud.Tests;

public class PlannerTextTests
{
    [Theory]
    [InlineData("""{"intents":[{"actionType":"noop","target":""}]}""")]
    [InlineData("""[{"actionType":"noop"}]""")]
    [InlineData("\"{\\\"intents\\\":[]}\"")]
    [InlineData("```json\n{\"intents\":[]}\n```")]
    [InlineData("prefix \"intents\": [] suffix")]
    public void LooksLikeJson_JsonShapes_AreTrue(string text)
    {
        Assert.True(PlannerText.LooksLikeJson(text));
        Assert.False(PlannerText.IsAnswer(text));
    }

    [Theory]
    [InlineData("The Save button is in the top-right corner.")]
    [InlineData("I couldn't find that window.")]
    [InlineData("")]
    [InlineData(null)]
    public void LooksLikeJson_NaturalLanguage_IsFalse(string? text)
    {
        Assert.False(PlannerText.LooksLikeJson(text));
        Assert.Equal(!string.IsNullOrWhiteSpace(text), PlannerText.IsAnswer(text));
    }

    [Fact]
    public void StripCodeFence_RemovesSurroundingFenceOnly()
    {
        Assert.Equal(
            """{"intents":[]}""",
            PlannerText.StripCodeFence("```json\n{\"intents\":[]}\n```"));
        Assert.Equal(
            "plain",
            PlannerText.StripCodeFence("plain"));
    }
}
