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
        var fallback = FakeProviderAdapter.Success("groq");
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
                    line.Contains("fallback=groq/openai/gpt-oss-120b", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CooldownExpiresAfterFiveMinutes_TriesPrimaryAgain()
    {
        var now = Start;
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "503"));
        var fallback = FakeProviderAdapter.Success("groq");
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
    public async Task LastResortRetry_WhenActiveFallbackFails_TriesCooledDownProviderOnce()
    {
        var now = Start;
        var attempt = 0;
        var primary = FakeProviderAdapter.Capture(
            "gemini",
            _ =>
            {
                attempt++;
                if (attempt == 1)
                {
                    throw new CloudPlannerHttpException(503, "503");
                }

                return new PlannerResponse(
                    new[]
                    {
                        new ActionIntent
                        {
                            ActionType = "click_element",
                            Target = "btn-primary",
                            Parameters = new Dictionary<string, string>()
                        }
                    },
                    false,
                    null);
            });
        var fallbackAttempt = 0;
        var fallback = FakeProviderAdapter.Capture(
            "groq",
            _ =>
            {
                fallbackAttempt++;
                if (fallbackAttempt >= 2)
                {
                    throw new CloudPlannerHttpException(503, "503");
                }

                return new PlannerResponse(
                    new[]
                    {
                        new ActionIntent
                        {
                            ActionType = "click_element",
                            Target = "btn-fallback",
                            Parameters = new Dictionary<string, string>()
                        }
                    },
                    false,
                    null);
            });
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(
            new IProviderAdapter[] { primary, fallback },
            runLog: runLog,
            utcNow: () => now,
            fallbackCooldown: TimeSpan.FromMinutes(5));

        var first = await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal("btn-fallback", first.Intents[0].Target);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(1, fallback.CallCount);

        // Gemini is cooled down; active Groq fails, so the cooled Gemini is
        // retried last-resort and recovers (clearing its cooldown).
        var second = await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal("btn-primary", second.Intents[0].Target);
        Assert.Equal(2, primary.CallCount);
        Assert.Equal(2, fallback.CallCount);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains(
                "all active failed; last-resort retry of cooled-down gemini/gemini-model",
                StringComparison.Ordinal));
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("cooldown cleared for gemini/gemini-model", StringComparison.Ordinal));

        // Primary is active again on the next call.
        var third = await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal("btn-primary", third.Intents[0].Target);
        Assert.Equal(3, primary.CallCount);
        Assert.Equal(2, fallback.CallCount);
    }

    [Fact]
    public async Task LastResortRetry_WhenCooledDownAlsoFails_ReturnsNoop()
    {
        var now = Start;
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "503"));
        var fallbackCall = 0;
        var fallback = FakeProviderAdapter.Capture(
            "groq",
            _ =>
            {
                fallbackCall++;
                if (fallbackCall == 1)
                {
                    return new PlannerResponse(
                        new[]
                        {
                            new ActionIntent
                            {
                                ActionType = "click_element",
                                Target = "btn-fallback",
                                Parameters = new Dictionary<string, string>()
                            }
                        },
                        false,
                        null);
                }

                throw new CloudPlannerHttpException(503, "503");
            });
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(
            new IProviderAdapter[] { primary, fallback },
            runLog: runLog,
            utcNow: () => now,
            fallbackCooldown: TimeSpan.FromMinutes(5));

        // First call fails primary retryably and succeeds through fallback,
        // pinning primary's cooldown.
        var first = await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal("btn-fallback", first.Intents[0].Target);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(1, fallback.CallCount);

        // Active fallback fails and the cooled-down last-resort retry fails
        // too, so the router returns a noop instead of throwing.
        var second = await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Empty(second.Intents.Where(intent => intent.ActionType != "noop"));
        Assert.Equal(2, primary.CallCount);
        Assert.Equal(2, fallback.CallCount);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains(
                "all active failed; last-resort retry of cooled-down gemini/gemini-model",
                StringComparison.Ordinal));
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("all providers failed; returning noop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RateLimitThenFallbackEmptyIntents_PinsSixtySecondCooldown()
    {
        var now = Start;
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerRateLimitException("429 from gemini"));
        var fallback = FakeProviderAdapter.Capture(
            "groq",
            _ => new PlannerResponse(
                Array.Empty<ActionIntent>(),
                false,
                """{"intents":[]}"""));
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(
            new IProviderAdapter[] { primary, fallback },
            runLog: runLog,
            utcNow: () => now,
            fallbackCooldown: TimeSpan.FromMinutes(5));

        var first = await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Empty(first.Intents);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(1, fallback.CallCount);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("cooldown set 60s", StringComparison.Ordinal) &&
                    line.Contains("gemini/gemini-model", StringComparison.Ordinal) &&
                    line.Contains("fallback=groq/openai/gpt-oss-120b", StringComparison.Ordinal));

        now = Start.AddSeconds(59);
        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(2, fallback.CallCount);

        now = Start.AddSeconds(60);
        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(2, primary.CallCount);
        Assert.Equal(3, fallback.CallCount);
    }

    [Fact]
    public async Task RateLimitHttpThenFallbackEmptyIntents_ShortCooldownCappedByFallbackCooldown()
    {
        var now = Start;
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(429, "429 from gemini"));
        var fallback = FakeProviderAdapter.Capture(
            "groq",
            _ => new PlannerResponse(
                Array.Empty<ActionIntent>(),
                false,
                """{"intents":[]}"""));
        var runLog = new RecordingRunLog();
        var router = new ProviderRouter(
            new IProviderAdapter[] { primary, fallback },
            runLog: runLog,
            utcNow: () => now,
            fallbackCooldown: TimeSpan.FromSeconds(30));

        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(1, primary.CallCount);
        Assert.Equal(1, fallback.CallCount);
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("cooldown set 30s", StringComparison.Ordinal));

        now = Start.AddSeconds(30);
        await router.PlanDetailedAsync(Request(), CancellationToken.None);
        Assert.Equal(2, primary.CallCount);
        Assert.Equal(2, fallback.CallCount);
    }

    [Fact]
    public async Task DiagnosticPing_BypassesCooldown()
    {
        var now = Start;
        var primary = FakeProviderAdapter.Failure(
            "gemini",
            new CloudPlannerHttpException(503, "503"));
        var fallback = FakeProviderAdapter.Success("groq");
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
