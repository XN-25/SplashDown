using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Tests;

public class ProviderRouterTests
{
    [Fact]
    public async Task PlanAsync_FirstSuccessWins()
    {
        var first = FakeProviderAdapter.Success("gemini");
        var second = FakeProviderAdapter.Success("openrouter");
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
        var second = FakeProviderAdapter.Success("openrouter");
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
        var second = FakeProviderAdapter.Success("nemotron");
        var router = new ProviderRouter(new IProviderAdapter[] { first, second });

        var intent = await router.PlanAsync(
            "Click the submit button",
            TestSupport.Grounding());

        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(1, second.CallCount);
    }

    [Fact]
    public async Task PlanAsync_AllAdaptersFail_ReturnsNoopWithoutThrowing()
    {
        var first = FakeProviderAdapter.Failure("gemini", new CloudPlannerException("bad json"));
        var second = FakeProviderAdapter.Failure("openrouter", new HttpRequestException("down"));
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
    public async Task PlanDetailedAsync_OpenRouterFirst_DropsVideo()
    {
        var openRouter = FakeProviderAdapter.Success("openrouter");
        var gemini = FakeProviderAdapter.Success("gemini");
        var router = new ProviderRouter(new IProviderAdapter[] { openRouter, gemini });

        await router.PlanDetailedAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        Assert.Single(openRouter.Requests);
        Assert.Null(openRouter.Requests[0].VideoClip);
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
        var second = FakeProviderAdapter.Success("openrouter");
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
        var second = FakeProviderAdapter.Success("openrouter");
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
        var second = FakeProviderAdapter.Success("openrouter");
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
        var second = FakeProviderAdapter.Success("openrouter");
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
            line => line.Contains("hop gemini/gemini-model -> openrouter/openrouter-model reason=503", StringComparison.Ordinal));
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
    public void Constructor_RequiresAtLeastOneAdapter()
    {
        Assert.Throws<ArgumentException>(
            () => new ProviderRouter(Array.Empty<IProviderAdapter>()));
    }
}
