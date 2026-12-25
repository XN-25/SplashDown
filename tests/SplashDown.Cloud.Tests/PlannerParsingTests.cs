using System.Text.Json;
using SplashDown.Cloud.Adapters;

namespace SplashDown.Cloud.Tests;

public class PlannerParsingTests
{
    private const string PlanJson =
        """{"intents":[{"actionType":"click_element","target":"btn-submit"}]}""";

    private const string BareArrayJson =
        """[{"actionType":"click_element","target":"btn-submit"}]""";

    private static GeminiProviderAdapter Gemini(RecordingTransport transport)
    {
        return new GeminiProviderAdapter(
            transport,
            TestSupport.GeminiEndpoint,
            new FakeSecretStore("gemini-key"));
    }

    private static GroqProviderAdapter Groq(RecordingTransport transport)
    {
        return new GroqProviderAdapter(
            transport,
            TestSupport.GroqEndpoint,
            new FakeSecretStore("groq-key"));
    }

    private static string GeminiEnvelope(params object[] parts)
    {
        return JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    content = new { parts },
                    finishReason = "STOP"
                }
            }
        });
    }

    private static string GeminiTextEnvelope(string text)
    {
        return GeminiEnvelope(new { text });
    }

    [Fact]
    public async Task Gemini_TextEnvelope_WithIntentsEnvelope_ParsesIntent()
    {
        var transport = new RecordingTransport(GeminiTextEnvelope(PlanJson));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-submit", intent.Target);
    }

    [Fact]
    public async Task Gemini_TextEnvelope_WithBareArray_ParsesIntent()
    {
        var transport = new RecordingTransport(GeminiTextEnvelope(BareArrayJson));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("btn-submit", intent.Target);
    }

    [Fact]
    public async Task Gemini_TextEnvelope_WithJsonStringLiteral_ParsesIntent()
    {
        var literal = JsonSerializer.Serialize(PlanJson);
        var transport = new RecordingTransport(GeminiTextEnvelope(literal));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Single(response.Intents);
    }

    [Fact]
    public async Task Gemini_FencedTextEnvelope_ParsesIntent()
    {
        var fenced = $"```json\n{PlanJson}\n```";
        var transport = new RecordingTransport(GeminiTextEnvelope(fenced));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Single(response.Intents);
    }

    [Fact]
    public async Task Gemini_FunctionCallPart_ParsesIntent()
    {
        var envelope = GeminiEnvelope(
            new
            {
                functionCall = new
                {
                    name = "splashdown_plan",
                    args = new
                    {
                        intents = new[]
                        {
                            new { actionType = "click_element", target = "btn-submit" }
                        }
                    }
                }
            });
        var transport = new RecordingTransport(envelope);

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("btn-submit", intent.Target);
    }

    [Fact]
    public async Task Gemini_ThoughtParts_AreNotConcatenatedIntoPayload()
    {
        var envelope = GeminiEnvelope(
            new { text = "I should click the submit button.", thought = true },
            new { text = PlanJson });
        var transport = new RecordingTransport(envelope);

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Single(response.Intents);
    }

    [Fact]
    public async Task OpenAi_ToolCallArguments_ParsesIntent()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiToolCallResponse(PlanJson));

        var response = await Groq(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-submit", intent.Target);
    }

    [Fact]
    public async Task OpenAi_ContentBareArray_ParsesIntent()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(BareArrayJson));

        var response = await Groq(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Single(response.Intents);
    }

    [Fact]
    public async Task NaturalLanguageReply_IsAnAnswer_NotAFailure()
    {
        const string answer = "I couldn't find a submit button on this screen.";
        var transport = new RecordingTransport(GeminiTextEnvelope(answer));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Empty(response.Intents);
        Assert.True(response.IsAnswer);
        Assert.Equal(answer, response.AnswerText);
    }

    [Fact]
    public async Task MalformedJson_ThrowsReadableFailure_WithoutEchoingPayload()
    {
        var transport = new RecordingTransport(GeminiTextEnvelope("{ not valid json"));
        var adapter = Gemini(transport);

        var ex = await Assert.ThrowsAsync<CloudPlannerException>(
            () => adapter.PlanAsync(TestSupport.Request(), CancellationToken.None));

        Assert.Contains("wasn't valid JSON", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not valid json", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CleanEmptyIntents_ReturnsEmptyWithoutThrowing()
    {
        var transport = new RecordingTransport(GeminiTextEnvelope("""{"intents":[]}"""));
        var adapter = Gemini(transport);

        var response = await adapter.PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Empty(response.Intents);
        Assert.False(response.IsAnswer);
        Assert.Equal("""{"intents":[]}""", response.RawText);
    }

    [Fact]
    public async Task IntentWithMissingOptionalFields_Parses()
    {
        var transport = new RecordingTransport(GeminiTextEnvelope("""{"intents":[{"actionType":"noop"}]}"""));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("noop", intent.ActionType);
        Assert.Equal(string.Empty, intent.Target);
        Assert.Empty(intent.Parameters);
    }

    [Fact]
    public async Task IntentWithAliasFieldNames_Parses()
    {
        var transport = new RecordingTransport(
            GeminiTextEnvelope("""{"intents":[{"action_type":"click_element","elementId":"btn-submit"}]}"""));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-submit", intent.Target);
    }

    [Fact]
    public async Task TopLevelOptionalArguments_AreMergedIntoParameters()
    {
        var transport = new RecordingTransport(
            GeminiTextEnvelope(
                """{"intents":[{"actionType":"type_text","target":"btn-submit","text":"hello"}]}"""));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("hello", intent.Parameters["text"]);
    }

    [Theory]
    [InlineData("""{"intents":[{"actionType":"hotkey","key":"alt+tab"}]}""")]
    [InlineData("""{"intents":[{"actionType":"press_key","key":"alt+tab"}]}""")]
    [InlineData("""{"intents":[{"actionType":"shortcut","parameters":{"key":"alt+tab"}}]}""")]
    [InlineData("""{"intents":[{"actionType":"send_key","parameters":{"shortcut":"alt+tab"}}]}""")]
    [InlineData("""{"intents":[{"actionType":"send_keys","parameters":{"combo":"alt+tab"}}]}""")]
    [InlineData("""{"intents":[{"actionType":"key_combo","parameters":{"key":"alt+tab"}}]}""")]
    [InlineData("""{"intents":[{"actionType":"key_combo","shortcut":"alt+tab"}]}""")]
    public async Task KeyActionAliases_NormalizeToKeyComboWithKeys(string payload)
    {
        var transport = new RecordingTransport(GeminiTextEnvelope(payload));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("key_combo", intent.ActionType);
        Assert.Equal("alt+tab", intent.Parameters["keys"]);
    }

    [Fact]
    public async Task KeyComboWithExistingKeys_KeepsCanonicalParameter()
    {
        var transport = new RecordingTransport(
            GeminiTextEnvelope(
                """{"intents":[{"actionType":"key_combo","parameters":{"keys":"ctrl+s","key":"alt+tab"}}]}"""));

        var response = await Gemini(transport).PlanAsync(
            TestSupport.Request(),
            CancellationToken.None);

        var intent = Assert.Single(response.Intents);
        Assert.Equal("key_combo", intent.ActionType);
        Assert.Equal("ctrl+s", intent.Parameters["keys"]);
    }

    [Theory]
    [InlineData("run_shell")]
    [InlineData("cmd")]
    [InlineData("powershell")]
    public async Task ShellActionTypes_RemainRejected(string actionType)
    {
        var payload =
            "{\"intents\":[{\"actionType\":\"" + actionType +
            "\",\"target\":\"btn-submit\",\"parameters\":{\"command\":\"dir\"}}]}";
        var transport = new RecordingTransport(GeminiTextEnvelope(payload));

        await Assert.ThrowsAsync<CloudPlannerException>(
            () => Gemini(transport).PlanAsync(TestSupport.Request(), CancellationToken.None));
    }

    [Fact]
    public async Task OutgoingRequest_IsLogged_WithoutApiKey_AndSystemInstructionRequiresActionableIntent()
    {
        const string key = "sk-never-logged-request-key";
        var runLog = new RecordingRunLog();
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = new GeminiProviderAdapter(
            transport,
            TestSupport.GeminiEndpoint,
            new FakeSecretStore(key),
            runLog);

        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        var line = Assert.Single(
            runLog.Lines,
            entry => entry.Contains("[request:gemini]", StringComparison.Ordinal));
        Assert.Contains("Click the submit button", line, StringComparison.Ordinal);
        Assert.Contains("grounding=1", line, StringComparison.Ordinal);
        Assert.Contains("host=generativelanguage.googleapis.com", line, StringComparison.Ordinal);
        Assert.Contains("schema=intents[actionType,target,parameters]", line, StringComparison.Ordinal);
        Assert.Contains("MUST return at least one concrete intent", line, StringComparison.Ordinal);
        Assert.Contains("thinking_level=medium", line, StringComparison.Ordinal);
        Assert.Contains("screenshot=attached-bytes-omitted", line, StringComparison.Ordinal);
        Assert.DoesNotContain(key, line, StringComparison.Ordinal);

        Assert.Contains(
            "MUST return at least one concrete intent",
            transport.LastRequestBody!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gemini_ThinkingLevel_DefaultsToMedium_InGenerationConfig()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);

        await Gemini(transport).PlanAsync(TestSupport.Request(), CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var generation = document.RootElement.GetProperty("generationConfig");
        Assert.Equal(
            "medium",
            generation.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
    }

    [Fact]
    public async Task Gemini_ThinkingLevel_Override_IsHonored_AndLogged()
    {
        var runLog = new RecordingRunLog();
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = new GeminiProviderAdapter(
            transport,
            TestSupport.GeminiEndpoint,
            new FakeSecretStore("thinking-key"),
            runLog,
            thinkingLevel: "high");

        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        Assert.Equal(
            "high",
            document.RootElement
                .GetProperty("generationConfig")
                .GetProperty("thinkingConfig")
                .GetProperty("thinkingLevel")
                .GetString());

        var requestLine = Assert.Single(
            runLog.Lines,
            line => line.Contains("[request:gemini]", StringComparison.Ordinal));
        Assert.Contains("model=test-gemini", requestLine, StringComparison.Ordinal);
        Assert.Contains("thinking_level=high", requestLine, StringComparison.Ordinal);
        Assert.DoesNotContain("thinking-key", requestLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gemini_InvalidThinkingLevel_FallsBackToMedium()
    {
        var adapter = new GeminiProviderAdapter(
            new RecordingTransport(TestSupport.PlanJson),
            TestSupport.GeminiEndpoint,
            new FakeSecretStore("k"),
            thinkingLevel: "turbo");

        Assert.Equal("medium", adapter.ThinkingLevel);
    }

    [Theory]
    [InlineData("gemma-4-31b-it", "medium", "minimal")]
    [InlineData("gemma-4-31b-it", "low", "minimal")]
    [InlineData("gemma-4-31b-it", "minimal", "minimal")]
    [InlineData("gemma-4-31b-it", "high", "high")]
    [InlineData("gemma-4-31b-it", "xhigh", "high")]
    [InlineData("gemini-3.8-flash", "minimal", "low")]
    [InlineData("gemini-3.8-flash", "medium", "medium")]
    [InlineData("gemini-3.8-flash", "high", "high")]
    public void ThinkingLevel_IsNormalizedPerModel(
        string model,
        string requested,
        string expected)
    {
        var adapter = new GeminiProviderAdapter(
            new RecordingTransport(TestSupport.PlanJson),
            TestSupport.GeminiEndpoint with { Model = model },
            new FakeSecretStore("k"),
            thinkingLevel: requested);

        Assert.Equal(expected, adapter.ThinkingLevel);
    }

    private sealed class RecordingRunLog : IRunLogSink
    {
        public List<string> Lines { get; } = [];

        public string? LastRawResponse => null;

        public string? LastError => null;

        public void RegisterSecret(string? secret)
        {
        }

        public void Log(string phase, string message)
        {
            Lines.Add($"[{phase}] {message}");
        }

        public void LogException(string phase, Exception exception, string? context = null)
        {
            Lines.Add($"[{phase}] exception: {exception.GetType().Name}: {exception.Message} ({context})");
        }

        public void LogRawResponse(string provider, string model, string? rawText)
        {
            Lines.Add($"[response] provider={provider} model={model} raw={rawText}");
        }

        public string ReadTail(int maxLines = 50)
        {
            var start = Math.Max(0, Lines.Count - maxLines);
            return string.Join(Environment.NewLine, Lines.Skip(start));
        }
    }
}
