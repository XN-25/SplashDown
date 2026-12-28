using SplashDown.App;
using SplashDown.Cloud;
using SplashDown.Core.Interfaces;
using SplashDown.Screen;

namespace SplashDown.App.Tests;

public class BootstrapperTests : IDisposable
{
    private readonly string _directory;
    private readonly string _settingsPath;

    public BootstrapperTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.App.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _settingsPath = Path.Combine(_directory, "settings.json");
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

    private SettingsStore NewSettings(string selectedProvider = "gemini")
    {
        var store = new SettingsStore(_settingsPath);
        store.Settings.SelectedProvider = selectedProvider;
        store.Save();
        return store;
    }

    [Fact]
    public void KeyAbsent_UsesNoApiKeyPlanner()
    {
        var secrets = new FakeProviderSecretStore();
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings(),
            transport: new FakeTransport("{}"));

        Assert.IsType<NoApiKeyPlanner>(bootstrapper.CurrentPlanner);
        Assert.False(bootstrapper.IsPlannerAvailable);
    }

    [Fact]
    public void KeyPresent_ForSelectedProvider_UsesRealCloudPlanner()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-gemini-test");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("gemini"),
            transport: new FakeTransport("{}"));

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.True(bootstrapper.IsPlannerAvailable);
        Assert.Equal("gemini", planner.Router.ProviderIds[0]);
    }

    [Fact]
    public void KeyPresent_ForDifferentProvider_UsesFallbackChain()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-gemini-test");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("groq"),
            transport: new FakeTransport("{}"));

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.True(bootstrapper.IsPlannerAvailable);
        Assert.Equal("gemini", planner.Router.ProviderIds[0]);
    }

    [Fact]
    public void GroqProvider_IsKnown_AndRoutesFirstWhenSelected()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("groq", "sk-groq-test");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("groq"),
            transport: new FakeTransport("{}"));

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.True(bootstrapper.IsPlannerAvailable);
        Assert.Equal("groq", planner.Router.ProviderIds[0]);
        Assert.Equal("qwen/qwen3.8-27b", AiProviderCatalog.DefaultModel("groq"));
    }

    [Fact]
    public void GeminiAndGroqKeys_WithCrossProviderFallback_OrdersQwenFirstThenGeminiThenGptOss()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-gemini-test");
        secrets.Save("groq", "sk-groq-test");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("gemini"),
            transport: new FakeTransport("{}"));

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.Equal(
            ["groq", "gemini", "gemini", "gemini", "groq"],
            planner.Router.ProviderIds);
    }

    [Fact]
    public void GeminiOnlyKey_NoGroqKey_KeepsGeminiFallbackOrder()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-gemini-test");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("gemini"),
            transport: new FakeTransport("{}"));

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.Equal(
            ["gemini", "gemini", "gemini"],
            planner.Router.ProviderIds);
    }

    [Fact]
    public void SelectedGroq_WithCrossProviderFallback_StillPrioritizesQwenThenGemini()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-gemini-test");
        secrets.Save("groq", "sk-groq-test");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("groq"),
            transport: new FakeTransport("{}"));

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.Equal(
            ["groq", "gemini", "gemini", "gemini", "groq"],
            planner.Router.ProviderIds);
    }

    [Fact]
    public async Task TestConnection_EmptyPlanReply_IsConnected_NotUnusableAction()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-gemini-test");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("gemini"),
            transport: new FakeTransport("""{"intents":[]}"""));

        var result = await bootstrapper.TestConnectionAsync(
            "gemini",
            "gemini-3.8-flash",
            string.Empty);

        Assert.True(result.Success);
        Assert.Equal("Connected.", result.Message);
    }

    [Fact]
    public void CrossProviderFallbackOff_UsesSelectedProviderOnly()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-gemini-test");
        secrets.Save("groq", "sk-groq-test");
        var groqSettings = NewSettings("groq");
        groqSettings.Settings.AllowCrossProviderFallback = false;
        groqSettings.Save();
        var groqBootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            groqSettings,
            transport: new FakeTransport("{}"));

        var groqPlanner = Assert.IsType<CloudPlanner>(groqBootstrapper.CurrentPlanner);
        Assert.All(
            groqPlanner.Router.ProviderIds,
            providerId => Assert.Equal("groq", providerId));

        var geminiSettings = NewSettings("gemini");
        geminiSettings.Settings.AllowCrossProviderFallback = false;
        geminiSettings.Save();
        var geminiBootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            geminiSettings,
            transport: new FakeTransport("{}"));

        var geminiPlanner = Assert.IsType<CloudPlanner>(geminiBootstrapper.CurrentPlanner);
        Assert.All(
            geminiPlanner.Router.ProviderIds,
            providerId => Assert.Equal("gemini", providerId));
    }

    [Fact]
    public void ReloadPlanner_SwapsRealAndNoKeyPlannersAtomically()
    {
        var secrets = new FakeProviderSecretStore();
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings(),
            transport: new FakeTransport("{}"));

        Assert.IsType<NoApiKeyPlanner>(bootstrapper.CurrentPlanner);
        Assert.False(bootstrapper.IsPlannerAvailable);

        secrets.Save("gemini", "sk-live-key");
        bootstrapper.ReloadPlanner();

        Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.True(bootstrapper.IsPlannerAvailable);

        secrets.Delete("gemini");
        bootstrapper.ReloadPlanner();

        Assert.IsType<NoApiKeyPlanner>(bootstrapper.CurrentPlanner);
        Assert.False(bootstrapper.IsPlannerAvailable);
    }

    [Fact]
    public void SaveAiSettings_StoresKeyInSecretStore_SavesNonSecretPrefs_AndReloadsPlanner()
    {
        const string key = "sk-saved-secret-value";
        var secrets = new FakeProviderSecretStore();
        var settings = NewSettings("gemini");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            transport: new FakeTransport("{}"));

        Assert.IsType<NoApiKeyPlanner>(bootstrapper.CurrentPlanner);

        var result = bootstrapper.SaveAiSettings("groq", "openai/gpt-oss-120b", key);

        Assert.True(result.Success);
        Assert.True(result.PlannerAvailable);
        Assert.Equal("Saved.", result.Message);
        Assert.True(secrets.TryRead("groq", out var storedKey));
        Assert.Equal(key, storedKey);

        var persistedSettings = File.ReadAllText(_settingsPath);
        Assert.Contains("groq", persistedSettings, StringComparison.Ordinal);
        Assert.Contains("openai/gpt-oss-120b", persistedSettings, StringComparison.Ordinal);
        Assert.DoesNotContain(key, persistedSettings, StringComparison.Ordinal);

        var reloaded = new SettingsStore(_settingsPath).Load();
        Assert.Equal("groq", reloaded.SelectedProvider);
        Assert.Equal("openai/gpt-oss-120b", reloaded.GetModelId("groq"));

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.Equal("groq", planner.Router.ProviderIds[0]);
        Assert.True(bootstrapper.IsPlannerAvailable);
    }

    [Fact]
    public void SaveAiSettings_RequiresKeyWhenNoStoredKeyExists()
    {
        var secrets = new FakeProviderSecretStore();
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings(),
            transport: new FakeTransport("{}"));

        var result = bootstrapper.SaveAiSettings("gemini", "gemini-3.8-flash", "   ");

        Assert.False(result.Success);
        Assert.IsType<NoApiKeyPlanner>(bootstrapper.CurrentPlanner);
        Assert.False(File.Exists(_settingsPath) && File.ReadAllText(_settingsPath).Contains("apiKey", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SaveAiSettings_BlankKeyKeepsExistingStoredKey()
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-existing");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("gemini"),
            transport: new FakeTransport("{}"));

        var result = bootstrapper.SaveAiSettings("groq", "openai/gpt-oss-120b", "sk-new-key");

        Assert.True(result.Success);
        Assert.True(secrets.TryRead("groq", out var key));
        Assert.Equal("sk-new-key", key);
        Assert.True(secrets.TryRead("gemini", out var oldKey));
        Assert.Equal("sk-existing", oldKey);
    }

    [Theory]
    [InlineData("gemini", "gsk_test", "That looks like a Groq key (gsk_...), not a Gemini key (AIza...).")]
    [InlineData("groq", "AIzaTest", "That looks like a Gemini key (AIza...), not a Groq key (gsk_...).")]
    public void SaveAiSettings_MismatchedKeyPrefix_RejectsWithoutOverwritingStoredKeys(
        string provider,
        string enteredKey,
        string expectedMessage)
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-existing-gemini");
        secrets.Save("groq", "gsk_existing-groq");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("gemini"),
            transport: new FakeTransport("{}"));

        var result = bootstrapper.SaveAiSettings(
            provider,
            AiProviderCatalog.DefaultModel(provider),
            enteredKey);

        Assert.False(result.Success);
        Assert.Equal(expectedMessage, result.Message);
        Assert.True(secrets.TryRead("gemini", out var geminiKey));
        Assert.Equal("sk-existing-gemini", geminiKey);
        Assert.True(secrets.TryRead("groq", out var groqKey));
        Assert.Equal("gsk_existing-groq", groqKey);
    }

    [Theory]
    [InlineData("gemini", "gsk_test", "That looks like a Groq key (gsk_...), not a Gemini key (AIza...).")]
    [InlineData("groq", "AIzaTest", "That looks like a Gemini key (AIza...), not a Groq key (gsk_...).")]
    public async Task TestConnection_MismatchedKeyPrefix_RejectsWithoutCallingTransportOrOverwritingKeys(
        string provider,
        string enteredKey,
        string expectedMessage)
    {
        var secrets = new FakeProviderSecretStore();
        secrets.Save("gemini", "sk-existing-gemini");
        secrets.Save("groq", "gsk_existing-groq");
        var transport = new FakeTransport("{}");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings("gemini"),
            transport: transport);

        var result = await bootstrapper.TestConnectionAsync(
            provider,
            AiProviderCatalog.DefaultModel(provider),
            enteredKey);

        Assert.False(result.Success);
        Assert.Equal(expectedMessage, result.Message);
        Assert.Empty(transport.Requests);
        Assert.True(secrets.TryRead("gemini", out var geminiKey));
        Assert.Equal("sk-existing-gemini", geminiKey);
        Assert.True(secrets.TryRead("groq", out var groqKey));
        Assert.Equal("gsk_existing-groq", groqKey);
    }

    [Fact]
    public async Task TestConnection_Success_UsesSelectedProviderAndReturnsConnected()
    {
        var secrets = new FakeProviderSecretStore();
        var transport = new FakeTransport("""{"intents":[{"actionType":"noop","target":""}]}""");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings(),
            transport: transport);

        var result = await bootstrapper.TestConnectionAsync("gemini", "gemini-test-model", "sk-typed-key");

        Assert.True(result.Success);
        Assert.Equal("Connected.", result.Message);
        var request = Assert.Single(transport.Requests);
        Assert.Contains("reply ok", request.Body, StringComparison.Ordinal);
        Assert.Contains("gemini-test-model", request.Endpoint.ToString(), StringComparison.Ordinal);
        Assert.Equal("sk-typed-key", request.Headers["x-goog-api-key"]);
    }

    [Theory]
    [InlineData("gemini", "gemini-3.8-flash", "AIzaTest-key")]
    [InlineData("groq", "qwen/qwen3.8-27b", "gsk_test-key")]
    public async Task TestConnection_BothProviders_SucceedWithFastThinkingAndStrictPayload(
        string provider,
        string model,
        string apiKey)
    {
        var secrets = new FakeProviderSecretStore();
        var transport = new FakeTransport("""{"intents":[]}""");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings(provider),
            transport: transport);

        var result = await bootstrapper.TestConnectionAsync(provider, model, apiKey);

        Assert.True(result.Success);
        Assert.Equal("Connected.", result.Message);
        var request = Assert.Single(transport.Requests);
        Assert.Contains("reply ok", request.Body, StringComparison.Ordinal);
        using var document = System.Text.Json.JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        if (provider == "gemini")
        {
            Assert.Equal(
                "low",
                root.GetProperty("generationConfig")
                    .GetProperty("thinkingConfig")
                    .GetProperty("thinkingLevel")
                    .GetString());
            Assert.Equal(apiKey, request.Headers["x-goog-api-key"]);
        }
        else
        {
            Assert.True(root.TryGetProperty("response_format", out _));
            Assert.False(root.TryGetProperty("tools", out _));
            Assert.False(root.TryGetProperty("tool_choice", out _));
            Assert.Equal($"Bearer {apiKey}", request.Headers["Authorization"]);
        }
    }

    [Fact]
    public async Task TestConnection_TransportFailure_ReturnsFriendlyFailure()
    {
        var secrets = new FakeProviderSecretStore();
        var transport = new FakeTransport(
            new CloudPlannerException("Provider 'gemini' request failed with status 401."));
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings(),
            transport: transport);

        var result = await bootstrapper.TestConnectionAsync("gemini", "gemini-3.8-flash", "sk-bad-key");

        Assert.False(result.Success);
        Assert.Equal("Couldn't connect. Check the key/provider.", result.Message);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task TestConnection_WithoutKey_DoesNotCallTransport()
    {
        var secrets = new FakeProviderSecretStore();
        var transport = new FakeTransport("{}");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            NewSettings(),
            transport: transport);

        var result = await bootstrapper.TestConnectionAsync("groq", "openai/gpt-oss-120b", "");

        Assert.False(result.Success);
        Assert.Equal("Couldn't connect. Check the key/provider.", result.Message);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task SwitchablePlanner_WithCapturedFrame_PassesScreenshotToRealRouter()
    {
        var adapter = new RecordingAdapter();
        var frame = new CapturedFrame([1, 2, 3, 4], 0, 0, 16, 16, "notepad");
        var planner = new SwitchablePlanner(
            new CloudPlanner(new ProviderRouter(new IProviderAdapter[] { adapter })),
            () => frame);

        var intent = await planner.PlanAsync("Click the OK button", []);

        Assert.Equal("click_element", intent.ActionType);
        var request = Assert.Single(adapter.Requests);
        var screenshot = Assert.Single(request.Screenshots);
        Assert.Equal(frame.PngBytes, screenshot);
    }

    private sealed class RecordingAdapter : IProviderAdapter
    {
        public List<PlannerRequest> Requests { get; } = [];

        public string ProviderId => "gemini";

        public ProviderCapabilities Capabilities => new(
            SupportsImages: true,
            SupportsVideo: true,
            SupportsLiveAudio: false,
            SupportsStructuredOutput: true,
            SupportsToolCalling: true);

        public Task<PlannerResponse> PlanAsync(PlannerRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var intent = new SplashDown.Core.Models.ActionIntent
            {
                ActionType = "click_element",
                Target = "btn-ok",
                Parameters = new Dictionary<string, string>()
            };
            return Task.FromResult(new PlannerResponse(
                new[] { intent },
                false,
                null));
        }
    }

    private sealed class FakeProviderSecretStore : IProviderSecretStore
    {
        private readonly Dictionary<string, string> _keys = new(StringComparer.OrdinalIgnoreCase);

        public void Save(string providerId, string apiKey)
        {
            _keys[providerId.Trim().ToLowerInvariant()] = apiKey;
        }

        public bool TryRead(string providerId, out string apiKey)
        {
            return _keys.TryGetValue(providerId.Trim().ToLowerInvariant(), out apiKey!);
        }

        public bool Delete(string providerId)
        {
            return _keys.Remove(providerId.Trim().ToLowerInvariant());
        }
    }

    private sealed class FakeTransport : ICloudTransport
    {
        private readonly string? _response;
        private readonly Exception? _error;

        public FakeTransport(string response)
        {
            _response = response;
        }

        public FakeTransport(Exception error)
        {
            _error = error;
        }

        public List<ProviderHttpRequest> Requests { get; } = [];

        public Task<string> SendAsync(string requestBody, CancellationToken ct)
        {
            throw new NotSupportedException("Routed requests expected.");
        }

        public Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return _error is not null
                ? Task.FromException<string>(_error)
                : Task.FromResult(_response!);
        }
    }
}
