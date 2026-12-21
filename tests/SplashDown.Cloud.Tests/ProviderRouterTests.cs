using SplashDown.Core.Interfaces;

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
    public void Constructor_RequiresAtLeastOneAdapter()
    {
        Assert.Throws<ArgumentException>(
            () => new ProviderRouter(Array.Empty<IProviderAdapter>()));
    }
}
