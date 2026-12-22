using System.Text.Json;
using SplashDown.Cloud.Adapters;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Tests;

public class CloudPlannerTests
{
    [Fact]
    public async Task PlanAsync_ValidJson_ReturnsExpectedActionIntent()
    {
        var planner = CreatePlanner(new RecordingTransport(TestSupport.PlanJson));

        var intent = await planner.PlanAsync("Click the submit button", TestSupport.Grounding());

        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-submit", intent.Target);
        Assert.Equal("user requested", intent.Parameters["reason"]);
    }

    [Fact]
    public async Task PlanAsync_MalformedJson_ReturnsNoop()
    {
        var planner = CreatePlanner(new RecordingTransport("this is not valid json"));

        var intent = await planner.PlanAsync("Click the submit button", TestSupport.Grounding());

        Assert.Equal("noop", intent.ActionType);
        Assert.Equal(string.Empty, intent.Target);
        Assert.Empty(intent.Parameters);
    }

    [Fact]
    public async Task PlanAsync_TransportThrows_ReturnsNoopWithoutCrashing()
    {
        var transport = new RecordingTransport(new HttpRequestException("simulated transport failure"));
        var planner = CreatePlanner(transport);

        var intent = await planner.PlanAsync("Click the submit button", TestSupport.Grounding());

        Assert.Equal("noop", intent.ActionType);
        Assert.Equal(1, transport.CallCount);
    }

    [Theory]
    [InlineData("""{"intents":[{"actionType":"","target":"btn-submit","parameters":{}}]}""")]
    [InlineData("""{"intents":[{"actionType":"click_element","target":"999,250","parameters":{}}]}""")]
    [InlineData("""{"intents":[{"actionType":"click_element","target":"unknown-id","parameters":{}}]}""")]
    [InlineData("""{"intents":[{"actionType":"run_shell","target":"btn-submit","parameters":{"command":"dir"}}]}""")]
    public async Task PlanAsync_InvalidOrUnsafeIntent_ReturnsNoop(string response)
    {
        var planner = CreatePlanner(new RecordingTransport(response));

        var intent = await planner.PlanAsync("Do something on screen", TestSupport.Grounding());

        Assert.Equal("noop", intent.ActionType);
    }

    [Fact]
    public async Task PlanAsync_RequestDeclaresSchemaAndIncludesElementMapWithoutKey()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var planner = CreatePlanner(transport);

        await planner.PlanAsync("Click the submit button", TestSupport.Grounding());

        var requestBody = transport.LastRequestBody!;
        using var requestDocument = JsonDocument.Parse(requestBody);
        var root = requestDocument.RootElement;
        var instruction = root
            .GetProperty("systemInstruction")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()!;
        var userText = root
            .GetProperty("contents")[0]
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()!;
        var schema = root
            .GetProperty("generationConfig")
            .GetProperty("responseSchema");

        Assert.Contains("element Id", instruction);
        Assert.Contains("click_coords", instruction);
        Assert.Contains("fallback", instruction);
        Assert.Contains("Never return shell commands or shell text", instruction);

        Assert.Contains("Click the submit button", userText);
        Assert.Contains("\"id\":\"btn-submit\"", userText);
        Assert.Contains("\"name\":\"Submit\"", userText);
        Assert.Contains("\"controlType\":\"Button\"", userText);
        Assert.Contains("\"boundingBox\":{\"x\":10,\"y\":20,\"width\":100,\"height\":30}", userText);

        Assert.Equal("OBJECT", schema.GetProperty("type").GetString());
        Assert.True(schema.GetProperty("properties").TryGetProperty("intents", out var intents));
        Assert.Equal("ARRAY", intents.GetProperty("type").GetString());

        Assert.DoesNotContain("AIza", requestBody);
        Assert.DoesNotContain("test-only-secret-key", requestBody);
        Assert.DoesNotContain("test-key", requestBody);
    }

    [Fact]
    public async Task LegacyConstructor_DelegatesToGeminiAdapter()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var planner = new CloudPlanner(transport, new FakeSecretStore("test-key"));

        var intent = await planner.PlanAsync("Click the submit button", TestSupport.Grounding());

        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-submit", intent.Target);
    }

    private static CloudPlanner CreatePlanner(ICloudTransport transport)
    {
        return new CloudPlanner(
            new ProviderRouter(new IProviderAdapter[]
            {
                new GeminiProviderAdapter(
                    transport,
                    TestSupport.GeminiEndpoint,
                    new FakeSecretStore("test-key"))
            }));
    }
}
