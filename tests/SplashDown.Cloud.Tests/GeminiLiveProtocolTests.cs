using System.Text.Json;
using SplashDown.Cloud.Live;

namespace SplashDown.Cloud.Tests;

public class GeminiLiveProtocolTests
{
    [Fact]
    public void BuildSetupMessage_IncludesHighMediaResolutionAndSlidingWindowCompression()
    {
        var options = new GeminiLiveOptions
        {
            Model = "gemini-4-live",
            ResponseModalities = ["TEXT"],
            EnableOutputTranscription = false,
            EnableInputTranscription = false
        };

        var json = GeminiLiveProtocol.BuildSetupMessage(options);
        using var document = JsonDocument.Parse(json);
        var setup = document.RootElement.GetProperty("setup");

        var generationConfig = setup.GetProperty("generationConfig");
        Assert.Equal("MEDIA_RESOLUTION_HIGH", generationConfig.GetProperty("mediaResolution").GetString());

        var compression = setup.GetProperty("contextWindowCompression");
        Assert.True(compression.TryGetProperty("slidingWindow", out var slidingWindow));
        Assert.Equal(JsonValueKind.Object, slidingWindow.ValueKind);
    }

    [Fact]
    public void BuildSetupMessage_KeepsExistingFields()
    {
        var options = new GeminiLiveOptions
        {
            Model = "gemini-4-live",
            ResponseModalities = ["TEXT", "AUDIO"],
            EnableOutputTranscription = true,
            EnableInputTranscription = true,
            SystemInstruction = "You are a helpful assistant.",
            Tools =
            [
                new LiveFunctionDeclaration("test_tool", "A test tool")
            ]
        };

        var json = GeminiLiveProtocol.BuildSetupMessage(options);
        using var document = JsonDocument.Parse(json);
        var setup = document.RootElement.GetProperty("setup");

        Assert.Equal("models/gemini-4-live", setup.GetProperty("model").GetString());
        Assert.True(setup.TryGetProperty("outputAudioTranscription", out _));
        Assert.True(setup.TryGetProperty("inputAudioTranscription", out _));
        Assert.True(setup.TryGetProperty("systemInstruction", out _));
        Assert.True(setup.TryGetProperty("tools", out _));
    }
}
