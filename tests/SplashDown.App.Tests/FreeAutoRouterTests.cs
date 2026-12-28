using SplashDown.App;
using SplashDown.Cloud;
using SplashDown.Core.Models;

namespace SplashDown.App.Tests;

public class ProviderFallbackTests : IDisposable
{
    private readonly string _directory;

    public ProviderFallbackTests()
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
    public async Task GeminiExhausted_CrossProviderFallback_UsesQwenFirstThenGeminiThenGptOss()
    {
        var secrets = new FakeSecrets();
        secrets.Save("gemini", "gemini-key");
        secrets.Save("groq", "groq-key");
        var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        settings.Settings.SelectedProvider = "gemini";
        settings.Settings.AllowCrossProviderFallback = true;
        settings.Save();
        var transport = new SequencedTransport(failuresBeforeSuccess: 4);
        var runLog = new FileRunLog(Path.Combine(_directory, "logs"));
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            transport: transport,
            runLog: runLog);

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        await planner.PlanDetailedAsync(
            new PlannerRequest(
                "click the editor",
                [
                    new UIElement
                    {
                        Id = "editor",
                        Name = "Editor",
                        ControlType = "Edit",
                        BoundingBox = new BoundingBox { X = 0, Y = 0, Width = 100, Height = 30 }
                    }
                ],
                Array.Empty<byte[]>(),
                null),
            CancellationToken.None);

        Assert.Equal(5, transport.Requests.Count);
        Assert.Contains("api.groq.com", transport.Requests[0].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains(
            "\"model\":\"qwen/qwen3.8-27b\"",
            transport.Requests[0].Body,
            StringComparison.Ordinal);
        Assert.Equal("none", ReasoningEffort(transport.Requests[0].Body));
        Assert.Contains("gemini-3.8-flash", transport.Requests[1].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("gemini-3.5-flash-lite", transport.Requests[2].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("gemma-4-31b-it", transport.Requests[3].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("api.groq.com", transport.Requests[4].Endpoint.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains(
            "\"model\":\"openai/gpt-oss-120b\"",
            transport.Requests[4].Body,
            StringComparison.Ordinal);
        Assert.DoesNotContain("image_url", transport.Requests[4].Body, StringComparison.Ordinal);

        var tail = runLog.ReadTail(100);
        Assert.Contains(
            "hop groq/qwen/qwen3.8-27b -> gemini/gemini-3.8-flash reason=429",
            tail,
            StringComparison.Ordinal);
        Assert.Contains(
            "hop gemini/gemini-3.8-flash -> gemini/gemini-3.5-flash-lite reason=429",
            tail,
            StringComparison.Ordinal);
        Assert.Contains(
            "hop gemini/gemini-3.5-flash-lite -> gemini/gemma-4-31b-it reason=429",
            tail,
            StringComparison.Ordinal);
        Assert.Contains(
            "hop gemini/gemma-4-31b-it -> groq/openai/gpt-oss-120b reason=429",
            tail,
            StringComparison.Ordinal);
    }

    private static string? ReasoningEffort(string body)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("reasoning_effort", out var effort)
            ? effort.GetString()
            : null;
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
    public void SaveGroq_PersistsSelectionAndKey()
    {
        var secrets = new FakeSecrets();
        secrets.Save("gemini", "gemini-key");
        var settings = new SettingsStore(Path.Combine(_directory, "settings.json"));
        settings.Settings.SelectedProvider = "gemini";
        settings.Save();
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(secrets, settings);

        var saved = bootstrapper.SaveAiSettings(
            "groq",
            "openai/gpt-oss-120b",
            "sk-groq");

        Assert.True(saved.Success);
        Assert.Equal("groq", new SettingsStore(settings.FilePath).Load().SelectedProvider);
        Assert.True(secrets.TryRead("groq", out var stored));
        Assert.Equal("sk-groq", stored);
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
