using System.Text.Json;
using SplashDown.App;

namespace SplashDown.App.Tests;

public class SettingsStoreTests : IDisposable
{
    private readonly string _directory;
    private readonly string _path;

    public SettingsStoreTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.App.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "settings.json");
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
    public void SaveAndLoad_RoundTripsNonSecretPreferences()
    {
        var store = new SettingsStore(_path);
        store.Settings.SelectedProvider = "openrouter";
        store.Settings.SetModelId("openrouter", "custom/openrouter-model");
        store.Settings.SetModelId("nemotron", "custom/nemotron-model");
        store.Settings.Theme = "Dark";
        store.Settings.Shortcut = "Ctrl+Shift+Space";
        store.Settings.ShowIn = "Tray";
        store.Settings.OpenAtLogin = true;
        store.Settings.VoiceEnabled = true;
        store.Settings.AskBefore = "Always ask";
        store.Settings.Access = "Safe actions only";

        store.Save();

        var reloaded = new SettingsStore(_path);
        var loaded = reloaded.Load();

        Assert.Equal("openrouter", loaded.SelectedProvider);
        Assert.Equal("custom/openrouter-model", loaded.GetModelId("openrouter"));
        Assert.Equal("custom/nemotron-model", loaded.GetModelId("nemotron"));
        Assert.Equal("gemini-3.8-flash", loaded.GetModelId("gemini"));
        Assert.Equal("Dark", loaded.Theme);
        Assert.Equal("Ctrl+Shift+Space", loaded.Shortcut);
        Assert.Equal("Tray", loaded.ShowIn);
        Assert.True(loaded.OpenAtLogin);
        Assert.True(loaded.VoiceEnabled);
        Assert.Equal("Always ask", loaded.AskBefore);
        Assert.Equal("Safe actions only", loaded.Access);
    }

    [Fact]
    public void Save_NeverWritesApiKeyMaterialToSettingsJson()
    {
        const string key = "sk-never-persist-this-secret";
        var raw = JsonSerializer.Serialize(new
        {
            SelectedProvider = "gemini",
            ModelIds = new Dictionary<string, string>
            {
                ["gemini"] = "gemini-helium"
            },
            ApiKey = key,
            api_key = key,
            Secret = key
        });
        File.WriteAllText(_path, raw);

        var store = new SettingsStore(_path);
        var loaded = store.Load();
        Assert.Equal("gemini", loaded.SelectedProvider);

        store.Save();
        var persisted = File.ReadAllText(_path);

        Assert.Contains("gemini-3.8-flash", persisted, StringComparison.Ordinal);
        Assert.DoesNotContain(key, persisted, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiKey", persisted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("api_key", persisted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secret", persisted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SavedJson_ContainsOnlyKnownNonSecretPreferenceFields()
    {
        var store = new SettingsStore(_path);
        store.Save();

        var json = File.ReadAllText(_path);
        using var document = JsonDocument.Parse(json);

        var names = document.RootElement
            .EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                "Access",
                "AllowCrossProviderFallback",
                "AskBefore",
                "ModelIds",
                "OpenAtLogin",
                "SelectedProvider",
                "Shortcut",
                "ShowIn",
                "Theme",
                "ThinkingLevel",
                "VoiceEnabled"
            ],
            names);
    }

    [Fact]
    public void Load_LegacyGeminiHelium_MigratesToGemini38Flash_ButKeepsCustomModels()
    {
        File.WriteAllText(
            _path,
            """{"SelectedProvider":"gemini","ModelIds":{"gemini":"gemini-helium"}}""");
        Assert.Equal(
            "gemini-3.8-flash",
            new SettingsStore(_path).Load().GetModelId("gemini"));

        File.WriteAllText(
            _path,
            """{"SelectedProvider":"gemini","ModelIds":{"gemini":"gemini-custom"}}""");
        Assert.Equal(
            "gemini-custom",
            new SettingsStore(_path).Load().GetModelId("gemini"));
    }

    [Fact]
    public void Load_MissingOrMalformedFile_ReturnsDefaults()
    {
        var store = new SettingsStore(_path);
        var defaults = store.Load();
        Assert.Equal("gemini", defaults.SelectedProvider);
        Assert.Equal("Ctrl+Alt+Space", defaults.Shortcut);
        Assert.Equal("Both", defaults.ShowIn);

        File.WriteAllText(_path, "{ not valid json");
        var malformed = new SettingsStore(_path).Load();
        Assert.Equal("gemini", malformed.SelectedProvider);
        Assert.Equal("gemini-3.8-flash", malformed.GetModelId("gemini"));
    }
}
