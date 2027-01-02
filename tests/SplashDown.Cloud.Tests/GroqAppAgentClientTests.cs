using System.Text.Json;
using SplashDown.Cloud.Adapters;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Tests;

public class GroqAppAgentClientTests
{
    private static readonly ProviderEndpoint GptOssEndpoint =
        new("groq", "openai/gpt-oss-120b", "https://api.groq.com/openai/v1");

    private static AppApiSpec CalculatorSpec()
    {
        return new AppApiSpec(
            "calculator",
            [
                new AppApiAction("press_1", "hotkey", "1", "", "", "", "Press 1"),
                new AppApiAction("press_2", "hotkey", "2", "", "", "", "Press 2"),
                new AppApiAction("equals", "hotkey", "enter", "", "", "", "Equals"),
                new AppApiAction("type_note", "uia_type", "", "edit-note", "Note", "Edit", "Type a note")
            ],
            DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task PlanAsync_HitsGroqEndpoint_WithStrictSchemaAndActionList()
    {
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(
            """{"done":true,"summary":"Compute 11.","steps":[{"action":"press_1","text":""},{"action":"press_1","text":""},{"action":"equals","text":""}]}"""));
        var runLog = new RecordingRunLog();
        var client = new GroqAppAgentClient(
            transport,
            GptOssEndpoint,
            new FakeSecretStore("super-secret-key-777"),
            runLog);

        var plan = await client.PlanAsync("press 1 then 1 then equals", CalculatorSpec(), CancellationToken.None);

        Assert.NotNull(plan);
        Assert.True(plan!.Done);
        Assert.Equal("Compute 11.", plan.Summary);
        Assert.Equal(3, plan.Steps.Count);
        Assert.Equal(new[] { "press_1", "press_1", "equals" }, plan.Steps.Select(step => step.Action));
        Assert.All(plan.Steps, step => Assert.Equal(string.Empty, step.Text));

        var request = transport.LastRequest!;
        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", request.Endpoint.AbsoluteUri);
        Assert.Equal("Bearer super-secret-key-777", request.Headers["Authorization"]);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var root = document.RootElement;
        Assert.Equal("openai/gpt-oss-120b", root.GetProperty("model").GetString());
        Assert.Equal(0, root.GetProperty("temperature").GetInt32());
        Assert.Equal(850, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("low", root.GetProperty("reasoning_effort").GetString());
        Assert.False(root.TryGetProperty("tools", out _));
        Assert.False(root.TryGetProperty("tool_choice", out _));

        var jsonSchema = root.GetProperty("response_format").GetProperty("json_schema");
        Assert.Equal("json_schema", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("app_agent_plan", jsonSchema.GetProperty("name").GetString());
        Assert.True(jsonSchema.GetProperty("strict").GetBoolean());
        var schema = jsonSchema.GetProperty("schema");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(
            new[] { "done", "summary", "steps" },
            schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray());
        var stepsSchema = schema.GetProperty("properties").GetProperty("steps");
        Assert.Equal(12, stepsSchema.GetProperty("maxItems").GetInt32());
        var items = stepsSchema.GetProperty("items");
        Assert.False(items.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(
            new[] { "action", "text" },
            items.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray());

        var systemPrompt = root.GetProperty("messages")[0].GetProperty("content").GetString() ?? string.Empty;
        var userContent = root.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
        Assert.DoesNotContain("image", systemPrompt.ToLowerInvariant(), StringComparison.Ordinal);
        Assert.Contains("never invent or use any action absent from the App API", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("set text to \"\" when the action needs no text", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("set done=false, steps=[]", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("start with 'clear' if available in the App API", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("press 1 then 1 then equals", userContent, StringComparison.Ordinal);
        Assert.Contains("press_1|hotkey|Press 1", userContent, StringComparison.Ordinal);
        Assert.Contains("type_note|uia_type|Type a note", userContent, StringComparison.Ordinal);

        Assert.DoesNotContain("super-secret-key-777", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain(runLog.Lines, line => line.Contains("super-secret-key-777", StringComparison.Ordinal));
        Assert.Contains(runLog.Lines, line => line.Contains("app=calculator", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlanAsync_ParsesAtMost12Steps_AndTrimsText()
    {
        var steps = Enumerable.Range(1, 14).Select(index => new
        {
            action = $"step_{index}",
            text = index == 1 ? "  hello  " : ""
        });
        var responseJson = JsonSerializer.Serialize(new
        {
            done = true,
            summary = "Many steps.",
            steps
        });
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(responseJson));
        var client = new GroqAppAgentClient(
            transport,
            GptOssEndpoint,
            new FakeSecretStore("k"));

        var plan = await client.PlanAsync("do many things", CalculatorSpec(), CancellationToken.None);

        Assert.NotNull(plan);
        Assert.Equal(12, plan!.Steps.Count);
        Assert.Equal("step_1", plan.Steps[0].Action);
        Assert.Equal("hello", plan.Steps[0].Text);
        Assert.Equal("step_12", plan.Steps[^1].Action);
        Assert.DoesNotContain(plan.Steps, step => step.Action == "step_13");
        Assert.Equal(12, GroqAppAgentClient.MaxSteps);
    }

    [Fact]
    public async Task PlanAsync_DoneFalseMissingActions_ParsesEmptySteps()
    {
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(
            """{"done":false,"summary":"No square action available.","steps":[]}"""));
        var client = new GroqAppAgentClient(
            transport,
            GptOssEndpoint,
            new FakeSecretStore("k"));

        var plan = await client.PlanAsync("square the number", CalculatorSpec(), CancellationToken.None);

        Assert.NotNull(plan);
        Assert.False(plan!.Done);
        Assert.Equal("No square action available.", plan.Summary);
        Assert.Empty(plan.Steps);
        Assert.Contains(
            "square the number",
            transport.LastRequestBody!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlanAsync_DefaultEndpoint_UsesGroqGptOss120b()
    {
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(
            """{"done":true,"summary":"Done.","steps":[]}"""));
        var client = new GroqAppAgentClient(transport, secretStore: new FakeSecretStore("k"));

        var plan = await client.PlanAsync("test", CalculatorSpec(), CancellationToken.None);

        Assert.NotNull(plan);
        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", transport.LastRequest!.Endpoint.AbsoluteUri);
        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        Assert.Equal("openai/gpt-oss-120b", document.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task PlanAsync_WithNoKey_ReturnsNullWithoutCallingTransport()
    {
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(
            """{"done":true,"summary":"Done.","steps":[]}"""));
        var client = new GroqAppAgentClient(transport, GptOssEndpoint, new FakeSecretStore(""));

        var plan = await client.PlanAsync("test", CalculatorSpec(), CancellationToken.None);

        Assert.Null(plan);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task PlanAsync_OnHttpFailure_ReturnsNullSafely()
    {
        var transport = new RecordingTransport(new InvalidOperationException("503 unavailable"));
        var client = new GroqAppAgentClient(transport, GptOssEndpoint, new FakeSecretStore("k"));

        var plan = await client.PlanAsync("test", CalculatorSpec(), CancellationToken.None);

        Assert.Null(plan);
        Assert.Equal(1, transport.CallCount);
    }

    [Fact]
    public async Task PlanAsync_OnTimeout_ReturnsNullSafely()
    {
        var transport = new RecordingTransport(new TaskCanceledException("simulated 12s timeout"));
        var client = new GroqAppAgentClient(transport, GptOssEndpoint, new FakeSecretStore("k"));

        var plan = await client.PlanAsync("test", CalculatorSpec(), CancellationToken.None);

        Assert.Null(plan);
    }

    [Fact]
    public async Task PlanAsync_OnParseFailure_ReturnsNullSafely()
    {
        var transport = new RecordingTransport("this is not json");
        var client = new GroqAppAgentClient(transport, GptOssEndpoint, new FakeSecretStore("k"));

        var plan = await client.PlanAsync("test", CalculatorSpec(), CancellationToken.None);

        Assert.Null(plan);
    }
}
