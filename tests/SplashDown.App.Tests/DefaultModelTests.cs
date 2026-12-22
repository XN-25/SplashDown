using SplashDown.App;
using SplashDown.Cloud;

namespace SplashDown.App.Tests;

public class DefaultModelTests
{
    [Fact]
    public void Gemini_DefaultModel_IsGemini38Flash()
    {
        Assert.Equal("gemini-3.8-flash", AiProviderCatalog.DefaultModel("gemini"));
        Assert.Equal("gemini-3.8-flash", new GeminiSettings().Model);
        Assert.Equal("gemini-3.8-flash", ProviderConfig.Default.Get("gemini").Model);
        Assert.Equal("gemini-3.8-flash", new AppSettings().GetModelId("gemini"));
    }

    [Theory]
    [InlineData("groq", "openai/gpt-oss-120b")]
    public void EveryProvider_HasCatalogDefaultModel(string providerId, string expected)
    {
        Assert.Equal(expected, AiProviderCatalog.DefaultModel(providerId));
        Assert.True(AiProviderCatalog.HasDefaultModel(providerId));
        Assert.Equal(expected, new AppSettings().GetModelId(providerId));
        Assert.Equal(expected, ProviderConfig.Default.Get(providerId).Model);
        Assert.Contains(expected, ModelCatalog.ModelsFor(providerId));
    }

    [Fact]
    public void SettingsStore_LoadWithoutModels_DefaultsEveryProvider()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.App.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "settings.json");
            File.WriteAllText(path, """{"SelectedProvider":"openrouter"}""");

            var loaded = new SettingsStore(path).Load();

            Assert.Equal("gemini-3.8-flash", loaded.GetModelId("gemini"));
            Assert.Equal("openai/gpt-oss-120b", loaded.GetModelId("groq"));
            Assert.True(loaded.ModelIds.ContainsKey("gemini"));
            Assert.True(loaded.ModelIds.ContainsKey("groq"));
            Assert.False(loaded.ModelIds.ContainsKey("openrouter"));
            Assert.False(loaded.ModelIds.ContainsKey("nemotron"));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void SaveAiSettings_RejectsEmptyModel()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.App.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
            settings.Settings.SelectedProvider = "gemini";
            settings.Save();
            var secrets = new FakeSecrets();
            var bootstrapper = OrchestratorBootstrapper.CreateForTesting(
                secrets,
                settings,
                transport: new StubTransport("{}"));

            var groq = bootstrapper.SaveAiSettings("groq", "   ", "sk-key");
            var gemini = bootstrapper.SaveAiSettings("gemini", string.Empty, "sk-key");

            Assert.False(groq.Success);
            Assert.Equal("Enter a model id.", groq.Message);
            Assert.False(gemini.Success);
            Assert.Equal("Enter a model id.", gemini.Message);
            Assert.False(secrets.TryRead("groq", out _));
            Assert.False(secrets.TryRead("gemini", out _));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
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

    private sealed class StubTransport : ICloudTransport
    {
        private readonly string _response;

        public StubTransport(string response)
        {
            _response = response;
        }

        public Task<string> SendAsync(string requestBody, CancellationToken ct)
        {
            throw new NotSupportedException();
        }

        public Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
        {
            return Task.FromResult(_response);
        }
    }
}
