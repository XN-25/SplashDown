using SplashDown.Cloud;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Tests;

public class ProviderRouterCooldownTests
{
    private static readonly DateTimeOffset Start =
        new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static PlannerRequest Request(bool ping = false)
    {
        return TestSupport.Request() with { IsDiagnosticPing = ping };
    }

    [Fact]
    public async Task PrimaryFailsRetryable_FallbackSucceeds_PinsFallbackForFiveMinutes()
    {
        var now = Start;
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "503"));
        var fallback = FakeProviderAdapter.Success("openrouter");
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(
            new IProviderAdapter[] { primary, fallback },
            runLog: runLog,
            utcNow: () => now,
            fallbackCooldown: TimeSpan.FromMinutes(5));

        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(1, fallback.CallCount);

        now = Start.AddMinutes(1);
        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(2, fallback.CallCount);

        now = Start.AddMinutes(4).AddSeconds(59);
        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(3, fallback.CallCount);

        Assert.Contains(
            runLog.Lines,
            line => line.Contains("cooldown set 300s", StringComparison.Ordinal) &&
                    line.Contains("gemini/gemini-model", StringComparison.Ordinal) &&
                    line.Contains("fallback=openrouter/openrouter-model", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CooldownExpiresAfterFiveMinutes_TriesPrimaryAgain()
    {
        var now = Start;
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "503"));
        var fallback = FakeProviderAdapter.Success("openrouter");
        var router = new ProviderRouter(
            new IProviderAdapter[] { primary, fallback },
            utcNow: () => now,
            fallbackCooldown: TimeSpan.FromMinutes(5));

        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(1, primary.CallCount);

        now = Start.AddMinutes(5);
        await router.PlanDetailedAsync(Request(), CancellationToken.None);

        Assert.Equal(2, primary.CallCount);
        Assert.Equal(2, fallback.CallCount);
    }

    [Fact]
    public async Task AllAdaptersInCooldown_ClearsAndRetriesPrimary()
    {
        var now = Start;
        // Same provider/model key on both adapters: pinning one pins both.
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "503"));
        var second = FakeProviderAdapter.Success("gemini");
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(
            new IProviderAdapter[] { primary, second },
            runLog: runLog,
            utcNow: () => now,
            fallbackCooldown: TimeSpan.FromMinutes(5));

        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(1, primary.CallCount);

        // Everything is cooled down: the router clears and retries in order.
        await router.PlanDetailedAsync(Request(), CancellationToken.None);

        Assert.Equal(2, primary.CallCount);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("all providers in cooldown; clearing cooldowns", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnosticPing_BypassesCooldown()
    {
        var now = Start;
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "503"));
        var fallback = FakeProviderAdapter.Success("openrouter");
        var router = new ProviderRouter(
            new IProviderAdapter[] { primary, fallback },
            utcNow: () => now,
            fallbackCooldown: TimeSpan.FromMinutes(5));

        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(1, primary.CallCount);

        await router.PlanDetailedAsync(Request(ping: true), CancellationToken.None);

        Assert.Equal(2, primary.CallCount);
    }
}
