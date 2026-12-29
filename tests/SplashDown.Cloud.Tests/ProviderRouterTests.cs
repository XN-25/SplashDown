using SplashDown.Cloud.Adapters;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Tests;

public class ProviderRouterTests
{
    private sealed class SlowProviderAdapter : IProviderAdapter
    {
        public string ProviderId => "gemini";
        public ProviderCapabilities Capabilities { get; } = new(true, true, false, true, true);
        public bool WasCancelled { get; private set; }

        public async Task<PlannerResponse> PlanAsync(PlannerRequest request, CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }

            throw new InvalidOperationException("The slow provider should never complete.");
        }
    }

    [Fact]
    public async Task PlanAsync_FirstSuccessWins()
    {
        var first = FakeProviderAdapter.Success("gemini");
        var second = FakeProviderAdapter.Success("groq");
        var router = new ProviderRouter(new IProviderAdapter[] { first, second });

        var intent = await router.PlanAsync(
            "Click the submit button",
            TestSupport.Grounding());

        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-submit", intent.Target);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(0, second.CallCount);
    }

    [Fact]
    public async Task PlanAsync_TransportFailure_AdvancesFallbackChain()
    {
        var first = FakeProviderAdapter.Failure("gemini", new HttpRequestException("boom"));
        var second = FakeProviderAdapter.Success("groq");
        var router = new ProviderRouter(new IProviderAdapter[] { first, second });

        var intent = await router.PlanAsync(
            "Click the submit button",
            TestSupport.Grounding());

        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(1, second.CallCount);
    }

    [Fact]
    public async Task PlanAsync_RateLimit_AdvancesFallbackChain()
    {
        var first = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerRateLimitException("429 from gemini"));
        var second = FakeProviderAdapter.Success("groq");
        var router = new ProviderRouter(new IProviderAdapter[] { first, second });

        var intent = await router.PlanAsync(
            "Click the submit button",
            TestSupport.Grounding());

        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(1, second.CallCount);
    }

    [Fact]
    public async Task PlanDetailedAsync_SlowProviderWithFallback_IsCancelledAtPerHopCap()
    {
        var first = new SlowProviderAdapter();
        var second = FakeProviderAdapter.Success("groq");
        var router = new ProviderRouter(
            new IProviderAdapter[] { first, second },
            fallbackHopTimeout: TimeSpan.FromMilliseconds(40));

        var response = await router.PlanDetailedAsync(TestSupport.Request(), CancellationToken.None);

        Assert.True(first.WasCancelled);
        Assert.Single(response.Intents);
        Assert.Equal(1, second.CallCount);
    }

    [Fact]
    public async Task PlanAsync_AllAdaptersFail_ReturnsNoopWithoutThrowing()
    {
        var first = FakeProviderAdapter.Failure("gemini", new CloudPlannerException("bad json"));
        var second = FakeProviderAdapter.Failure("groq", new HttpRequestException("down"));
        var router = new ProviderRouter(new IProviderAdapter[] { first, second });

        var intent = await router.PlanAsync(
            "Click the submit button",
            TestSupport.Grounding());

        Assert.Equal("noop", intent.ActionType);
        Assert.Equal(string.Empty, intent.Target);
        Assert.Empty(intent.Parameters);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(1, second.CallCount);
    }

    [Fact]
    public async Task PlanDetailedAsync_GeminiFirst_AttachesVideo()
    {
        var gemini = FakeProviderAdapter.Success("gemini");
        var router = new ProviderRouter(new IProviderAdapter[] { gemini });

        await router.PlanDetailedAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        Assert.Single(gemini.Requests);
        Assert.Same(TestSupport.VideoBytes, gemini.Requests[0].VideoClip);
    }

    [Fact]
    public async Task PlanDetailedAsync_GroqFirst_DropsVideo()
    {
        var groq = FakeProviderAdapter.Success("groq");
        var gemini = FakeProviderAdapter.Success("gemini");
        var router = new ProviderRouter(new IProviderAdapter[] { groq, gemini });

        await router.PlanDetailedAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        Assert.Single(groq.Requests);
        Assert.Null(groq.Requests[0].VideoClip);
        Assert.Equal(0, gemini.CallCount);
    }

    [Fact]
    public async Task PlanAsync_Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var adapter = FakeProviderAdapter.Success("gemini");
        var router = new ProviderRouter(new IProviderAdapter[] { adapter });

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => router.PlanAsync("Click the submit button", TestSupport.Grounding(), cts.Token));

        Assert.Equal(0, adapter.CallCount);
    }

    [Fact]
    public async Task PlanAsync_NonRetryableHttpError_FailsFastWithoutFallback()
    {
        var first = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(404, "Provider 'gemini' request failed with status 404."));
        var second = FakeProviderAdapter.Success("groq");
        var router = new ProviderRouter(new IProviderAdapter[] { first, second });

        var ex = await Assert.ThrowsAsync<CloudPlannerHttpException>(
            () => router.PlanAsync("Click the submit button", TestSupport.Grounding()));

        Assert.Equal(404, ex.StatusCode);
        Assert.False(ex.IsRetryable);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(0, second.CallCount);
    }

    [Fact]
    public async Task PlanDetailedAsync_AnswerWithNoIntents_IsReturnedWithoutFallback()
    {
        var first = FakeProviderAdapter.Capture(
            "gemini",
            _ => new PlannerResponse(
                Array.Empty<ActionIntent>(),
                false,
                "I couldn't find that button."));
        var second = FakeProviderAdapter.Success("groq");
        var router = new ProviderRouter(new IProviderAdapter[] { first, second });

        var response = await router.PlanDetailedAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.True(response.IsAnswer);
        Assert.Equal("I couldn't find that button.", response.AnswerText);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(0, second.CallCount);
    }

    [Fact]
    public async Task PlanDetailedAsync_JsonWithNoIntents_ReturnsEmptyPlanWithoutFallback()
    {
        var first = FakeProviderAdapter.Capture(
            "gemini",
            _ => new PlannerResponse(
                Array.Empty<ActionIntent>(),
                false,
                """{"intents":[]}"""));
        var second = FakeProviderAdapter.Success("groq");
        var router = new ProviderRouter(new IProviderAdapter[] { first, second });

        var response = await router.PlanDetailedAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Empty(response.Intents);
        Assert.False(response.IsAnswer);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(0, second.CallCount);
    }

    [Fact]
    public async Task PlanDetailedAsync_503_FallsBackToNextProvider_AndLogsHop()
    {
        var first = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "Provider 'gemini' request failed with status 503."));
        var second = FakeProviderAdapter.Success("groq");
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(
            new IProviderAdapter[] { first, second },
            runLog: runLog);

        var response = await router.PlanDetailedAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Single(response.Intents);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(1, second.CallCount);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("hop gemini/gemini-model -> groq/openai/gpt-oss-120b reason=503", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlanDetailedAsync_503_WithNoAlternative_LogsNoneAndReturnsNoop()
    {
        var only = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "Provider 'gemini' request failed with status 503."));
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(new IProviderAdapter[] { only }, runLog: runLog);

        var response = await router.PlanDetailedAsync(
            TestSupport.Request(),
            CancellationToken.None);

        Assert.Single(response.Intents);
        Assert.Equal("noop", response.Intents[0].ActionType);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("hop gemini/gemini-model -> none reason=503", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlanDetailedAsync_TextOnlyAdapter_WithoutGrounding_IsSkippedWithLog()
    {
        var groq = FakeProviderAdapter.Success("groq");
        var gemini = FakeProviderAdapter.Success("gemini");
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(new IProviderAdapter[] { groq, gemini }, runLog: runLog);
        var request = TestSupport.Request() with { Grounding = Array.Empty<UIElement>() };

        var response = await router.PlanDetailedAsync(request, CancellationToken.None);

        Assert.Equal(0, groq.CallCount);
        Assert.Equal(1, gemini.CallCount);
        Assert.Single(response.Intents);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains(
                "[router] skip groq/openai/gpt-oss-120b reason=no-grounding-for-text-only-model",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlanDetailedAsync_TextOnlyAdapter_WithGrounding_StripsScreenshotsAndVideo()
    {
        var groq = FakeProviderAdapter.Success("groq");
        var router = new ProviderRouter(new IProviderAdapter[] { groq });

        await router.PlanDetailedAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        var sent = Assert.Single(groq.Requests);
        Assert.Empty(sent.Screenshots);
        Assert.Null(sent.VideoClip);
        Assert.Single(sent.Grounding);
    }

    [Fact]
    public async Task PlanDetailedAsync_RoutesScreenshotsToQwen_AndStripsThemForGptOssFallback()
    {
        var qwenTransport = new RecordingTransport(new HttpRequestException("qwen busy"));
        var gptTransport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var qwen = new GroqProviderAdapter(
            qwenTransport,
            TestSupport.GroqQwenEndpoint,
            new FakeSecretStore("groq-key"));
        var gpt = new GroqProviderAdapter(
            gptTransport,
            TestSupport.GroqEndpoint,
            new FakeSecretStore("groq-key"));
        var router = new ProviderRouter(new IProviderAdapter[] { qwen, gpt });

        var response = await router.PlanDetailedAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        Assert.Single(response.Intents);
        var qwenBody = Assert.Single(qwenTransport.Requests).Body;
        Assert.Contains("image_url", qwenBody, StringComparison.Ordinal);
        using (var document = System.Text.Json.JsonDocument.Parse(qwenBody))
        {
            var imageUrl = document.RootElement
                .GetProperty("messages")[1]
                .GetProperty("content")
                .EnumerateArray()
                .Single(part => part.GetProperty("type").GetString() == "image_url")
                .GetProperty("image_url")
                .GetProperty("url")
                .GetString()!;
            Assert.Contains(
                Convert.ToBase64String(TestSupport.ScreenshotBytes),
                imageUrl,
                StringComparison.Ordinal);
        }

        var gptBody = Assert.Single(gptTransport.Requests).Body;
        Assert.DoesNotContain("image_url", gptBody, StringComparison.Ordinal);
        Assert.DoesNotContain(
            Convert.ToBase64String(TestSupport.ScreenshotBytes),
            gptBody,
            StringComparison.Ordinal);
        Assert.Contains("Submit", gptBody, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_RequiresAtLeastOneAdapter()
    {
        Assert.Throws<ArgumentException>(
            () => new ProviderRouter(Array.Empty<IProviderAdapter>()));
    }
}
