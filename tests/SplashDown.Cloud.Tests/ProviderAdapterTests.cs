using System.Text.Json;
using SplashDown.Cloud.Adapters;

namespace SplashDown.Cloud.Tests;

public class ProviderAdapterTests
{
    [Fact]
    public void Capabilities_MatchProviderMatrix()
    {
        var gemini = CreateGemini(new RecordingTransport(TestSupport.PlanJson));
        var openRouter = CreateOpenRouter(new RecordingTransport(TestSupport.PlanJson));
        var nemotron = CreateNemotron(new RecordingTransport(TestSupport.PlanJson));

        Assert.Equal(new ProviderCapabilities(true, true, false, true, true, true), gemini.Capabilities);
        Assert.Equal(new ProviderCapabilities(true, false, false, true, true), openRouter.Capabilities);
        Assert.Equal(new ProviderCapabilities(true, false, false, true, true), nemotron.Capabilities);

        Assert.True(gemini.Capabilities.SupportsThinking);
        Assert.False(openRouter.Capabilities.SupportsThinking);
        Assert.False(nemotron.Capabilities.SupportsThinking);

        Assert.True(gemini.Capabilities.SupportsVideo);
        Assert.False(openRouter.Capabilities.SupportsVideo);
        Assert.False(nemotron.Capabilities.SupportsVideo);
    }

    [Fact]
    public async Task Gemini_AttachesVideo_AndDeclaresResponseSchema()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = CreateGemini(transport);

        var response = await adapter.PlanAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        Assert.True(response.UsedVideo);
        Assert.Single(response.Intents);
        Assert.Equal("click_element", response.Intents[0].ActionType);
        Assert.Equal("btn-submit", response.Intents[0].Target);
        Assert.Equal("user requested", response.Intents[0].Parameters["reason"]);

        var body = transport.LastRequestBody!;

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var inlineData = root.GetProperty("contents")[0]
            .GetProperty("parts")
            .EnumerateArray()
            .Where(part => part.TryGetProperty("inlineData", out _))
            .Select(part => part.GetProperty("inlineData"))
            .ToList();

        Assert.Contains(
            inlineData,
            data => data.GetProperty("mimeType").GetString() == "image/png" &&
                    data.GetProperty("data").GetString() ==
                        Convert.ToBase64String(TestSupport.ScreenshotBytes));
        Assert.Contains(
            inlineData,
            data => data.GetProperty("mimeType").GetString() == "video/mp4" &&
                    data.GetProperty("data").GetString() ==
                        Convert.ToBase64String(TestSupport.VideoBytes));

        var generationConfig = root.GetProperty("generationConfig");
        Assert.Equal("application/json", generationConfig.GetProperty("responseMimeType").GetString());

        var schema = generationConfig.GetProperty("responseSchema");
        Assert.Equal("OBJECT", schema.GetProperty("type").GetString());
        Assert.True(schema.GetProperty("properties").TryGetProperty("intents", out var intents));
        Assert.Equal("ARRAY", intents.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Gemini_UsesDeclaredKeyHeaderAndConfiguredEndpoint()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = CreateGemini(transport, new FakeSecretStore("gemini-key"));

        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        var request = transport.LastRequest!;
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models/test-gemini:generateContent",
            request.Endpoint.AbsoluteUri);
        Assert.Equal("gemini-key", request.Headers["x-goog-api-key"]);
        Assert.DoesNotContain("gemini-key", request.Body);
    }

    [Fact]
    public async Task OpenRouter_NeverSendsVideo_AndUsesImageParts()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiToolCallResponse(TestSupport.PlanJson));
        var adapter = CreateOpenRouter(transport, new FakeSecretStore("openrouter-key"));

        var response = await adapter.PlanAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        Assert.False(response.UsedVideo);
        Assert.Equal("btn-submit", response.Intents[0].Target);

        var body = transport.LastRequestBody!;
        Assert.DoesNotContain(Convert.ToBase64String(TestSupport.VideoBytes), body);
        Assert.DoesNotContain("video/mp4", body);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal("function", root.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal(
            "splashdown_plan",
            root.GetProperty("tools")[0]
                .GetProperty("function")
                .GetProperty("name")
                .GetString());
        Assert.True(root.GetProperty("response_format").TryGetProperty("json_schema", out _));

        var images = root.GetProperty("messages")[1]
            .GetProperty("content")
            .EnumerateArray()
            .Where(part => part.GetProperty("type").GetString() == "image_url")
            .Select(part => part.GetProperty("image_url").GetProperty("url").GetString())
            .ToList();
        Assert.Single(images);
        Assert.Equal(
            $"data:image/png;base64,{Convert.ToBase64String(TestSupport.ScreenshotBytes)}",
            images[0]);

        Assert.Equal(
            "https://openrouter.ai/api/v1/chat/completions",
            transport.LastRequest!.Endpoint.AbsoluteUri);
        Assert.Equal("Bearer openrouter-key", transport.LastRequest.Headers["Authorization"]);
    }

    [Fact]
    public async Task Nemotron_NeverSendsVideo_AndParsesJsonContent()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var adapter = CreateNemotron(transport, new FakeSecretStore("nemotron-key"));

        var response = await adapter.PlanAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        Assert.False(response.UsedVideo);
        Assert.Single(response.Intents);
        Assert.Equal("click_element", response.Intents[0].ActionType);
        Assert.Equal("btn-submit", response.Intents[0].Target);

        var body = transport.LastRequestBody!;
        Assert.DoesNotContain(Convert.ToBase64String(TestSupport.VideoBytes), body);
        Assert.DoesNotContain("video/mp4", body);

        using var document = JsonDocument.Parse(body);
        var images = document.RootElement
            .GetProperty("messages")[1]
            .GetProperty("content")
            .EnumerateArray()
            .Where(part => part.GetProperty("type").GetString() == "image_url")
            .Select(part => part.GetProperty("image_url").GetProperty("url").GetString())
            .ToList();
        Assert.Single(images);
        Assert.Equal(
            $"data:image/png;base64,{Convert.ToBase64String(TestSupport.ScreenshotBytes)}",
            images[0]);

        Assert.Equal(
            "https://integrate.api.nvidia.com/v1/chat/completions",
            transport.LastRequest!.Endpoint.AbsoluteUri);
        Assert.Equal("Bearer nemotron-key", transport.LastRequest.Headers["Authorization"]);
    }

    [Fact]
    public async Task MalformedResponse_ThrowsAndRouterFallsBackToNoop()
    {
        var transport = new RecordingTransport("this is not valid json");
        var adapter = CreateGemini(transport);

        await Assert.ThrowsAsync<CloudPlannerException>(
            () => adapter.PlanAsync(TestSupport.Request(), CancellationToken.None));

        var router = new ProviderRouter(new IProviderAdapter[] { adapter });
        var intent = await router.PlanAsync(
            "Click the submit button",
            TestSupport.Grounding());

        Assert.Equal("noop", intent.ActionType);
        Assert.Equal(string.Empty, intent.Target);
        Assert.Empty(intent.Parameters);
    }

    [Fact]
    public async Task MissingKey_ThrowsWithoutSendingRequest()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = CreateOpenRouter(transport, new FakeSecretStore("   "));

        await Assert.ThrowsAsync<CloudPlannerException>(
            () => adapter.PlanAsync(TestSupport.Request(), CancellationToken.None));

        Assert.Equal(0, transport.CallCount);
    }

    [Fact]
    public async Task KeyIsReadAtCallTime()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiToolCallResponse(TestSupport.PlanJson));
        var secretStore = new FakeSecretStore("first-key");
        var adapter = CreateOpenRouter(transport, secretStore);

        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);
        secretStore.SetKey("second-key");
        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        Assert.Equal(2, secretStore.ReadCount);
        Assert.Equal("Bearer first-key", transport.Requests[0].Headers["Authorization"]);
        Assert.Equal("Bearer second-key", transport.Requests[1].Headers["Authorization"]);
        Assert.DoesNotContain("first-key", transport.Requests[0].Body);
        Assert.DoesNotContain("second-key", transport.Requests[1].Body);
    }

    [Fact]
    public async Task Gemini_And_OpenRouter_SerializeNonFiniteGroundingWithoutThrowing()
    {
        var request = TestSupport.Request() with
        {
            Grounding =
            [
                .. TestSupport.Grounding(),
                new SplashDown.Core.Models.UIElement
                {
                    Id = "btn-nan",
                    Name = "Broken",
                    ControlType = "Button",
                    BoundingBox = new SplashDown.Core.Models.BoundingBox
                    {
                        X = double.NaN,
                        Y = double.PositiveInfinity,
                        Width = double.NegativeInfinity,
                        Height = 0
                    }
                }
            ]
        };

        var geminiTransport = new RecordingTransport(TestSupport.PlanJson);
        var gemini = CreateGemini(geminiTransport);
        await gemini.PlanAsync(request, CancellationToken.None);

        var openRouterTransport = new RecordingTransport(
            TestSupport.OpenAiToolCallResponse(TestSupport.PlanJson));
        var openRouter = CreateOpenRouter(openRouterTransport);
        await openRouter.PlanAsync(request, CancellationToken.None);

        foreach (var body in new[]
                 {
                     geminiTransport.LastRequestBody!,
                     openRouterTransport.LastRequestBody!
                 })
        {
            Assert.DoesNotContain("NaN", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Infinity", body, StringComparison.Ordinal);
            using var document = JsonDocument.Parse(body);
            Assert.NotEqual(JsonValueKind.Undefined, document.RootElement.ValueKind);
        }
    }

    private static GeminiProviderAdapter CreateGemini(
        RecordingTransport transport,
        FakeSecretStore? secretStore = null)
    {
        return new GeminiProviderAdapter(
            transport,
            TestSupport.GeminiEndpoint,
            secretStore ?? new FakeSecretStore("gemini-key"));
    }

    private static OpenRouterProviderAdapter CreateOpenRouter(
        RecordingTransport transport,
        FakeSecretStore? secretStore = null)
    {
        return new OpenRouterProviderAdapter(
            transport,
            TestSupport.OpenRouterEndpoint,
            secretStore ?? new FakeSecretStore("openrouter-key"));
    }

    private static NemotronProviderAdapter CreateNemotron(
        RecordingTransport transport,
        FakeSecretStore? secretStore = null)
    {
        return new NemotronProviderAdapter(
            transport,
            TestSupport.NemotronEndpoint,
            secretStore ?? new FakeSecretStore("nemotron-key"));
    }
}
