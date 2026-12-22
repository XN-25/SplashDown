using SplashDown.App;
using SplashDown.Cloud;

namespace SplashDown.App.Tests;

public class FreeAutoRouterTests : IDisposable
{
    private readonly string _directory;

    public FreeAutoRouterTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.App.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task FreeAuto_ExpandsToFreeModelsOfEveryKeyedProvider_AndFailsOver()
    {
        var secrets = new FakeSecrets();
        secrets.Save("gemini", "gemini-key");
        secrets.Save("openrouter", "openrouter-key");
        var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        settings.Settings.SelectedProvider = AiProviderCatalog.FreeAuto;
        settings.Save();
        var transport = new SequencedTransport(failuresBeforeSuccess: 3);
        var runLog = new FileRunLog(Path.Combine(_directory, "logs"));
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            transport: transport,
            runLog: runLog);

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        await planner.PlanAsync("click the editor", []);

        Assert.Equal(4, transport.Requests.Count);
        Assert.Contains("gemini-3.8-flash", transport.Requests[0].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("gemini-3.5-flash-lite", transport.Requests[1].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("gemma-4-31b-it", transport.Requests[2].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains(
            "\"model\":\"nvidia/nemotron-3.5-lightning:free\"",
            transport.Requests[3].Body,
            StringComparison.Ordinal);

        var tail = runLog.ReadTail(100);
        Assert.Contains(
            "hop gemini/gemini-3.8-flash -> gemini/gemini-3.5-flash-lite reason=429",
            tail,
            StringComparison.Ordinal);
        Assert.Contains(
            "hop gemini/gemini-3.5-flash-lite -> gemini/gemma-4-31b-it reason=429",
            tail,
            StringComparison.Ordinal);
        Assert.Contains(
            "hop gemini/gemma-4-31b-it -> openrouter/nvidia/nemotron-3.5-lightning:free reason=429",
            tail,
            StringComparison.Ordinal);

        foreach (var request in transport.Requests)
        {
            Assert.DoesNotContain("gemini-4-carbon", request.Endpoint.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain("gemini-4-carbon", request.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("google/gemini-helium", request.Endpoint.AbsoluteUri, StringComparison.Ordinal);
            Assert.DoesNotContain("google/gemini-helium", request.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SelectedGemini_Orders38FlashThen35LiteThenGemmaFallback()
    {
        var secrets = new FakeSecrets();
        secrets.Save("gemini", "gemini-key");
        var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        settings.Settings.SelectedProvider = "gemini";
        settings.Save();
        var transport = new SequencedTransport(failuresBeforeSuccess: 2);
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            transport: transport);

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        await planner.PlanAsync("click the editor", []);

        Assert.Equal(3, transport.Requests.Count);
        Assert.Contains("gemini-3.8-flash", transport.Requests[0].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("gemini-3.5-flash-lite", transport.Requests[1].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("gemma-4-31b-it", transport.Requests[2].Endpoint.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveFreeAuto_PersistsSelection_WithoutStoringAKey()
    {
        var secrets = new FakeSecrets();
        secrets.Save("gemini", "gemini-key");
        var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        settings.Settings.SelectedProvider = "gemini";
        settings.Save();
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(secrets, settings);

        var saved = bootstrapper.SaveAiSettings("free-auto", string.Empty, null);
        var rejectedKey = bootstrapper.SaveAiSettings("free-auto", string.Empty, "sk-should-not-save");

        Assert.True(saved.Success);
        Assert.False(rejectedKey.Success);
        Assert.Equal("Choose a provider to save a key.", rejectedKey.Message);
        Assert.Equal("free-auto", new SettingsStore(settings.FilePath).Load().SelectedProvider);
        Assert.False(secrets.TryRead("free-auto", out _));
    }

    private sealed class FakeSecrets : IProviderSecretStore
    {
        private readonly Dictionary<string, string> _keys = new(StringComparer.OrdinalIgnoreCase);

        public void Save(string providerId, string apiKey) => _keys[providerId] = apiKey;

        public bool TryRead(string providerId, out string apiKey)
        {
            return _keys.TryGetValue(providerId, out apiKey!);
        }

        public bool Delete(string providerId) => _keys.Remove(providerId);
    }

    private sealed class SequencedTransport : ICloudTransport
    {
        private readonly int _failuresBeforeSuccess;
        private int _calls;

        public SequencedTransport(int failuresBeforeSuccess)
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
        }

        public List<ProviderHttpRequest> Requests { get; } = [];

        public Task<string> SendAsync(string requestBody, CancellationToken ct)
        {
            throw new NotSupportedException("Routed requests expected.");
        }

        public Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            _calls++;
            if (_calls <= _failuresBeforeSuccess)
            {
                return Task.FromException<string>(
                    new CloudPlannerRateLimitException("Provider rate-limited the request."));
            }

            return Task.FromResult("""{"intents":[{"actionType":"noop","target":""}]}""");
        }
    }
}
