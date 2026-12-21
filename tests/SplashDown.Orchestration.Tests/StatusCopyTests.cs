using SplashDown.Orchestration;

namespace SplashDown.Orchestration.Tests;

public class StatusCopyTests
{
    private static readonly string[] ForbiddenEngineeringTerms =
    [
        "orchestrat",
        "capturing",
        "target window",
        "retrying",
        "retry",
        "provider",
        "mechanism",
        "gemini",
        "openrouter",
        "nemotron",
        "cloudplanner",
        "settlewatcher",
        "executor",
        "grounding",
        "intent",
        "verified=",
        "actiontype",
        "transport",
    ];

    [Fact]
    public void AllUserFacingStatuses_AvoidEngineeringTerms()
    {
        Assert.NotEmpty(StatusNarrator.All);

        foreach (var status in StatusNarrator.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(status));
            foreach (var term in ForbiddenEngineeringTerms)
            {
                Assert.DoesNotContain(term, status, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Theory]
    [InlineData(StatusPhase.Capture, "Looking at your screen…")]
    [InlineData(StatusPhase.Ground, "Looking at your screen…")]
    [InlineData(StatusPhase.Plan, "Thinking…")]
    [InlineData(StatusPhase.Execute, "Working on it…")]
    [InlineData(StatusPhase.Settle, "Checking it worked…")]
    [InlineData(StatusPhase.Verify, "Checking it worked…")]
    [InlineData(StatusPhase.Success, "Done.")]
    [InlineData(StatusPhase.Blocked, "I can't do that safely.")]
    [InlineData(StatusPhase.NoKey, "Add an AI key in Settings to get started.")]
    [InlineData(StatusPhase.TransientFailure, "That didn't work. Try again.")]
    [InlineData(StatusPhase.ExecuteFailed, "I couldn't perform that action.")]
    [InlineData(StatusPhase.VerifyFailed, "I did it but couldn't confirm it worked.")]
    [InlineData(StatusPhase.ServiceBusy, "The AI service is busy right now. Try again, or add a backup AI in Settings.")]
    [InlineData(StatusPhase.ReadyNoKey, "Ready — add an AI key in Settings")]
    [InlineData(StatusPhase.Stopped, "Stopped.")]
    public void PhaseMap_UsesExpectedFriendlyCopy(StatusPhase phase, string expected)
    {
        Assert.Equal(expected, StatusNarrator.For(phase));
    }

    [Fact]
    public void EveryPhase_MapsToCopyInPublishedList()
    {
        foreach (var phase in Enum.GetValues<StatusPhase>())
        {
            var copy = StatusNarrator.For(phase);
            Assert.Contains(copy, StatusNarrator.All);
        }
    }
}
