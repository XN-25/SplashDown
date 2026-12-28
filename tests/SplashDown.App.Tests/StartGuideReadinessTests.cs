namespace SplashDown.App.Tests;

public class StartGuideReadinessTests
{
    [Fact]
    public void OnlyGeminiSaved_IsNotReady_MissingGroq()
    {
        var readiness = StartGuideWindow.ComputeReadiness(
            geminiSaved: true,
            geminiEntered: false,
            groqSaved: false,
            groqEntered: false);

        Assert.False(readiness.IsReady);
        Assert.False(readiness.GeminiMissing);
        Assert.True(readiness.GroqMissing);
        Assert.Equal(
            "\u25CB Add your Groq key in AI & Keys to continue",
            readiness.FooterText);
    }

    [Fact]
    public void OnlyGeminiEntered_IsNotReady_MissingGroq()
    {
        var readiness = StartGuideWindow.ComputeReadiness(
            geminiSaved: false,
            geminiEntered: true,
            groqSaved: false,
            groqEntered: false);

        Assert.False(readiness.IsReady);
        Assert.False(readiness.GeminiMissing);
        Assert.True(readiness.GroqMissing);
    }

    [Fact]
    public void OnlyGroqSaved_IsNotReady_MissingGemini()
    {
        var readiness = StartGuideWindow.ComputeReadiness(
            geminiSaved: false,
            geminiEntered: false,
            groqSaved: true,
            groqEntered: false);

        Assert.False(readiness.IsReady);
        Assert.True(readiness.GeminiMissing);
        Assert.False(readiness.GroqMissing);
        Assert.Equal(
            "\u25CB Add your Gemini key in AI & Keys to continue",
            readiness.FooterText);
    }

    [Fact]
    public void OnlyGroqEntered_IsNotReady_MissingGemini()
    {
        var readiness = StartGuideWindow.ComputeReadiness(
            geminiSaved: false,
            geminiEntered: false,
            groqSaved: false,
            groqEntered: true);

        Assert.False(readiness.IsReady);
        Assert.True(readiness.GeminiMissing);
        Assert.False(readiness.GroqMissing);
    }

    [Fact]
    public void NeitherKey_IsNotReady_MissingBoth()
    {
        var readiness = StartGuideWindow.ComputeReadiness(
            geminiSaved: false,
            geminiEntered: false,
            groqSaved: false,
            groqEntered: false);

        Assert.False(readiness.IsReady);
        Assert.True(readiness.GeminiMissing);
        Assert.True(readiness.GroqMissing);
        Assert.Equal(
            "\u25CB Add your Gemini key in AI & Keys to continue",
            readiness.FooterText);
    }

    [Theory]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, false)]
    public void BothGeminiAndGroq_AreReady(
        bool geminiSaved,
        bool geminiEntered,
        bool groqSaved,
        bool groqEntered)
    {
        var readiness = StartGuideWindow.ComputeReadiness(
            geminiSaved,
            geminiEntered,
            groqSaved,
            groqEntered);

        Assert.True(readiness.IsReady);
        Assert.False(readiness.GeminiMissing);
        Assert.False(readiness.GroqMissing);
        Assert.Equal(
            "\u25CF Ready \u2014 Gemini & Groq keys ready",
            readiness.FooterText);
    }
}
