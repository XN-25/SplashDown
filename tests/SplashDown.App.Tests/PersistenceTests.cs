using SplashDown.App;
using SplashDown.Cloud;

namespace SplashDown.App.Tests;

public class PersistenceTests : IDisposable
{
    private readonly string _directory;
    private readonly string _settingsPath;

    public PersistenceTests()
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

    [Fact]
    public void SaveAiSettings_StoresKeyUnderSplashDownSelectedProviderResource_AndPersistsProviderAndModel()
    {
        const string key = "sk-persist-openrouter-secret";
        var vault = new FakeCredentialVault();
        var secrets = new CredentialVaultSecretStore(vault);
        var settings = new SettingsStore(_settingsPath);
        settings.Load();
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            transport: new RecordingTransport("""{"intents":[{"actionType":"noop","target":""}]}"""));

        var result = bootstrapper.SaveAiSettings("openrouter", "custom/model-v1", key);

        Assert.True(result.Success);
        var entry = Assert.Single(vault.Entries);
        Assert.Equal("SplashDown.openrouter", entry.Resource);
        Assert.Equal("openrouter", entry.UserName);
        Assert.Equal(key, entry.Password);
        Assert.False(secrets.TryRead("gemini", out _));

        var reloaded = new SettingsStore(_settingsPath).Load();
        Assert.Equal("openrouter", reloaded.SelectedProvider);
        Assert.Equal("custom/model-v1", reloaded.GetModelId("openrouter"));
        Assert.Equal("gemini-3.8-flash", reloaded.GetModelId("gemini"));
        Assert.Equal("nvidia/nemotron-3.5-lightning", reloaded.GetModelId("nemotron"));

        var json = File.ReadAllText(_settingsPath);
        Assert.DoesNotContain(key, json, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveAiSettings_PersistsPerProviderModels_AndProviderSwitchLoadsSavedValues()
    {
        var secrets = new FakeCredentialVaultStore();
        var settings = new SettingsStore(_settingsPath);
        settings.Load();
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            transport: new RecordingTransport("""{"intents":[{"actionType":"noop","target":""}]}"""));

        Assert.True(bootstrapper.SaveAiSettings("gemini", "gemini-custom", "sk-gemini").Success);
        Assert.True(bootstrapper.SaveAiSettings("openrouter", "openrouter/custom", "sk-openrouter").Success);
        Assert.True(bootstrapper.SaveAiSettings("nemotron", "nvidia/custom", "sk-nemotron").Success);
        Assert.True(bootstrapper.SaveAiSettings("openrouter", "openrouter/custom", string.Empty).Success);

        var reloaded = new SettingsStore(_settingsPath).Load();
        Assert.Equal("openrouter", reloaded.SelectedProvider);
        Assert.Equal("gemini-custom", reloaded.GetModelId("gemini"));
        Assert.Equal("openrouter/custom", reloaded.GetModelId("openrouter"));
        Assert.Equal("nvidia/custom", reloaded.GetModelId("nemotron"));
        Assert.True(secrets.TryRead("gemini", out var geminiKey));
        Assert.True(secrets.TryRead("openrouter", out var openRouterKey));
        Assert.True(secrets.TryRead("nemotron", out var nemotronKey));
        Assert.Equal("sk-gemini", geminiKey);
        Assert.Equal("sk-openrouter", openRouterKey);
        Assert.Equal("sk-nemotron", nemotronKey);
    }

    [Fact]
    public async Task ReloadPlanner_UsesSelectedProvider_SavedModel_AndSavedKey()
    {
        const string savedKey = "sk-reloaded-secret-key";
        var secrets = new FakeCredentialVaultStore();
        var settings = new SettingsStore(_settingsPath);
        settings.Load();
        var transport = new RecordingTransport(
            """{"intents":[{"actionType":"noop","target":""}]}""");
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            explicitApiKey: "sk-explicit-fallback",
            transport: transport);

        Assert.True(bootstrapper.SaveAiSettings("openrouter", "deepseek/deepseek-v4.1-flash:free", savedKey).Success);
        Assert.True(bootstrapper.SaveAiSettings("openrouter", "deepseek/deepseek-v4.1-flash:free", string.Empty).Success);

        var planner = Assert.IsType<CloudPlanner>(bootstrapper.CurrentPlanner);
        Assert.Equal("openrouter", planner.Router.ProviderIds[0]);

        await planner.PlanAsync("click save", []);

        var request = Assert.Single(transport.Requests);
        Assert.Contains(
            "\"model\":\"deepseek/deepseek-v4.1-flash:free\"",
            request.Body,
            StringComparison.Ordinal);
        Assert.Equal($"Bearer {savedKey}", request.Headers["Authorization"]);
        Assert.DoesNotContain("sk-explicit-fallback", request.Headers["Authorization"], StringComparison.Ordinal);
    }

    [Fact]
    public void ReloadPlanner_AfterSettingsReload_ReadsPersistedProviderModelAndKey()
    {
        var vault = new FakeCredentialVault();
        var secrets = new CredentialVaultSecretStore(vault);
        var settings = new SettingsStore(_settingsPath);
        settings.Load();
        var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            settings,
            transport: new RecordingTransport("""{"intents":[{"actionType":"noop","target":""}]}"""));

        Assert.True(bootstrapper.SaveAiSettings("gemini", "gemini-saved", "sk-gemini-key").Success);

        // Simulate an app restart with the same persisted settings + vault.
        var restartedSettings = new SettingsStore(_settingsPath);
        restartedSettings.Load();
        var restarted = OrchestratorBootstrapper.CreateForTesting(
            secrets,
            restartedSettings,
            transport: new RecordingTransport("""{"intents":[{"actionType":"noop","target":""}]}"""));

        var planner = Assert.IsType<CloudPlanner>(restarted.CurrentPlanner);
        Assert.Equal("gemini", planner.Router.ProviderIds[0]);
        Assert.Equal("gemini-saved", restartedSettings.Settings.GetModelId("gemini"));
        Assert.True(restarted.HasKeyForProvider("gemini"));
    }

    [Fact]
    public void ThinkingLevel_DefaultsToMedium_RoundTrips_AndNormalizesUnknown()
    {
        var store = new SettingsStore(_settingsPath);
        Assert.Equal("medium", store.Load().ThinkingLevel);

        store.Settings.ThinkingLevel = "high";
        store.Save();
        Assert.Equal("high", new SettingsStore(_settingsPath).Load().ThinkingLevel);

        store.Settings.ThinkingLevel = "not-a-level";
        store.Save();
        Assert.Equal("medium", new SettingsStore(_settingsPath).Load().ThinkingLevel);
    }

    private sealed class FakeCredentialVault : ICredentialVault
    {
        public List<(string Resource, string UserName, string Password)> Entries { get; } = [];

        public void Save(string resource, string userName, string password)
        {
            Entries.RemoveAll(entry => entry.Resource == resource && entry.UserName == userName);
            Entries.Add((resource, userName, password));
        }

        public bool TryRead(string resource, string userName, out string password)
        {
            var match = Entries.FirstOrDefault(
                entry => entry.Resource == resource && entry.UserName == userName);
            password = match.Password ?? string.Empty;
            return match.Resource is not null;
        }

        public bool Delete(string resource, string userName)
        {
            return Entries.RemoveAll(
                entry => entry.Resource == resource && entry.UserName == userName) > 0;
        }
    }

    private sealed class FakeCredentialVaultStore : IProviderSecretStore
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

    private sealed class RecordingTransport : ICloudTransport
    {
        private readonly string _response;

        public RecordingTransport(string response)
        {
            _response = response;
        }

        public List<ProviderHttpRequest> Requests { get; } = [];

        public Task<string> SendAsync(string requestBody, CancellationToken ct)
        {
            throw new NotSupportedException("Routed requests expected.");
        }

        public Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_response);
        }
    }
}
