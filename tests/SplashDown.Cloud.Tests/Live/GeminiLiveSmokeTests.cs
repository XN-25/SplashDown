using SplashDown.Cloud;
using SplashDown.Cloud.Live;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Tests.Live;

public class GeminiLiveSmokeTests
{
    private sealed class EnvSecretStore : ISecretStore
    {
        private readonly string _key;

        public EnvSecretStore(string key)
        {
            _key = key;
        }

        public string GetApiKey() => _key;
    }

    [Fact]
    [Trait("Category", "LiveSmoke")]
    public async Task LiveSmoke_ConnectsAndExecutesToolCall_WhenEnabled()
    {
        if (Environment.GetEnvironmentVariable("SPLASHDOWN_LIVE_SMOKE") != "1")
        {
            // Normal dotnet test runs stay 100% offline.
            return;
        }

        var key = Environment.GetEnvironmentVariable("SPLASHDOWN_TEST_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            try
            {
                key = new CredentialVaultSecretStore().GetApiKey();
            }
            catch
            {
                // Vault unavailable: keep the clear assertion below.
            }
        }

        Assert.True(
            !string.IsNullOrWhiteSpace(key),
            "SPLASHDOWN_LIVE_SMOKE=1 requires SPLASHDOWN_TEST_KEY or a Gemini key in Credential Manager.");

        var options = new GeminiLiveOptions
        {
            SystemInstruction = "You are a test agent. Call the click tool when asked.",
            Tools =
            [
                new LiveFunctionDeclaration(
                    "click",
                    "Click at the requested screen coordinates.",
                    new
                    {
                        type = "object",
                        properties = new
                        {
                            x = new { type = "integer" },
                            y = new { type = "integer" }
                        },
                        required = new[] { "x", "y" }
                    })
            ]
        };

        await using var client = new GeminiLiveClient(new EnvSecretStore(key!), options);
        await client.ConnectAsync();
        await client.SendClientTextAsync("Please call click at x=120 and y=240 right now.");

        LiveToolCallEvent? callEvent = null;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && callEvent is null)
        {
            callEvent = await client.ReceiveEventAsync() as LiveToolCallEvent;
        }

        Assert.NotNull(callEvent);
        var call = Assert.Single(callEvent!.Calls);
        Assert.Equal("click", call.Name);

        await client.SendToolResponsesAsync(
            [new LiveToolResult(call.Id, call.Name, new { ok = true })]);
        Assert.NotNull(await client.ReceiveEventAsync());
        await client.CloseAsync();
    }
}
