using System.Text.Json;
using SplashDown.Cloud.Adapters;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Tests;

public class GroqFileAgentClientTests
{
    private static readonly ProviderEndpoint KiloEndpoint =
        new("groq", "openai/gpt-oss-120b", "https://api.groq.com/openai/v1");

    [Fact]
    public async Task PlanAsync_HitsGroqEndpoint_WithCorrectModelAndTokens()
    {
        var transport = new RecordingTransport(
            """{"choices":[{"message":{"content":"{\"done\":true,\"summary\":\"Done.\",\"operations\":[]}"}}]}""");
        var client = new GroqFileAgentClient(
            transport,
            KiloEndpoint,
            new FakeSecretStore("groq-secret-key"));

        var plan = await client.PlanAsync("organize files", "Root: C:\\Downloads", CancellationToken.None);

        Assert.NotNull(plan);
        Assert.True(plan!.Done);
        Assert.Equal("Done.", plan.Summary);

        var request = transport.LastRequest!;
        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", request.Endpoint.AbsoluteUri);
        Assert.Equal("Bearer groq-secret-key", request.Headers["Authorization"]);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var root = document.RootElement;
        Assert.Equal("openai/gpt-oss-120b", root.GetProperty("model").GetString());
        Assert.Equal(850, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("low", root.GetProperty("reasoning_effort").GetString());
        Assert.False(root.TryGetProperty("tools", out _));
        Assert.False(root.TryGetProperty("tool_choice", out _));

        var jsonSchema = root.GetProperty("response_format").GetProperty("json_schema");
        Assert.True(jsonSchema.GetProperty("strict").GetBoolean());
        var schema = jsonSchema.GetProperty("schema");
        var required = schema.GetProperty("properties")
            .GetProperty("operations")
            .GetProperty("items")
            .GetProperty("required")
            .EnumerateArray()
            .Select(x => x.GetString())
            .ToArray();
        Assert.Equal(
            new[] { "op", "path", "destination", "new_name", "find", "replace", "content", "overwrite" },
            required);

        // No images sent
        Assert.DoesNotContain("image_url", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("image", transport.LastRequestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlanAsync_DoesNotLogApiKey()
    {
        var transport = new RecordingTransport(
            """{"choices":[{"message":{"content":"{\"done\":true,\"summary\":\"Done.\",\"operations\":[]}"}}]}""");
        var client = new GroqFileAgentClient(
            transport,
            KiloEndpoint,
            new FakeSecretStore("super-secret-key-12345"));

        await client.PlanAsync("test", "context", CancellationToken.None);

        Assert.DoesNotContain("super-secret-key-12345", transport.LastRequestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlanAsync_WithNoKey_ReturnsNull()
    {
        var transport = new RecordingTransport(
            """{"choices":[{"message":{"content":"{}"}}]}""");
        var client = new GroqFileAgentClient(
            transport,
            KiloEndpoint,
            new FakeSecretStore(""));

        var plan = await client.PlanAsync("test", "context", CancellationToken.None);

        Assert.Null(plan);
        Assert.Empty(transport.Requests);
    }
}