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

    private static OpenRouterProviderAdapter OpenRouter(RecordingTransport transport)
    {
        return new OpenRouterProviderAdapter(
            transport,
            TestSupport.OpenRouterEndpoint,
            new FakeSecretStore("openrouter-key"));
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

        var response = await OpenRouter(transport).PlanAsync(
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

        var response = await OpenRouter(transport).PlanAsync(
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
    public async Task ValidJsonWithoutIntents_ThrowsReadableFailure()
    {
        var transport = new RecordingTransport(GeminiTextEnvelope("""{"intents":[]}"""));
        var adapter = Gemini(transport);

        var ex = await Assert.ThrowsAsync<CloudPlannerException>(
            () => adapter.PlanAsync(TestSupport.Request(), CancellationToken.None));

        Assert.Contains("usable action", ex.Message, StringComparison.OrdinalIgnoreCase);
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
}
