using SplashDown.Cloud.Decisions;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Tests.Decisions;

/// <summary>
/// Opt-in live smoke test for the Decisions API wire format. Stays offline and
/// does nothing unless <c>SPLASHDOWN_DECISION_SMOKE=1</c>, so the default
/// <c>dotnet test</c> run never touches the network.
/// </summary>
public class GeminiDecisionSmokeTests
{
    // 32x32 white PNG with a black bar; small enough to stay well under the
    // compression threshold and never logged.
    private const string SmallPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAYAAABzenr0AAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAABVSURBVFhH7Y4xCgAxAML8/6d7e1y9dknAJSAk5zGhuI0BFZDk15EyPKxHyvCwHinDw3qkDA/rkTI8rEfK8LAeKcPDeqTNZQwwwAADDDDAAAMMeB7wARhnswQMHCREAAAAAElFTkSuQmCC";

    [Fact]
    [Trait("Category", "DecisionSmoke")]
    public async Task DecisionSmoke_VerifyAndClassify_Returns200()
    {
        if (Environment.GetEnvironmentVariable("SPLASHDOWN_DECISION_SMOKE") != "1")
        {
            return;
        }

        var key = Environment.GetEnvironmentVariable("SPLASHDOWN_TEST_KEY");
        ISecretStore secretStore;
        if (!string.IsNullOrWhiteSpace(key))
        {
            secretStore = new FakeSecretStore(key);
        }
        else
        {
            var vault = new CredentialVaultSecretStore();
            secretStore = vault;
            if (string.IsNullOrWhiteSpace(vault.GetApiKey()))
            {
                return;
            }
        }

        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        var transport = new HttpCloudTransport(httpClient);
        var client = new GeminiDecisionClient(transport, secretStore);
        var frame = Convert.FromBase64String(SmallPngBase64);

        var difficulty = await client.ClassifyDifficultyAsync(
            "Click the Save button",
            frame,
            CancellationToken.None);
        Assert.True(Enum.IsDefined(difficulty));

        var judgment = await client.VerifyGoalAsync(
            "Click the Save button",
            frame,
            frame,
            ["click_element btn-save"],
            CancellationToken.None);

        Assert.True(judgment.WasEvaluated);
        Assert.True(double.IsFinite(judgment.Probability));
        Assert.InRange(judgment.Probability, 0d, 1d);
    }
}
