using System.Text.Json;
using Microsoft.UI.Xaml;
using SplashDown.App;
using SplashDown.Orchestration;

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

    [Theory]
    [InlineData(null, "System")]
    [InlineData("", "System")]
    [InlineData("   ", "System")]
    [InlineData("System", "System")]
    [InlineData("system", "System")]
    [InlineData("Light", "Light")]
    [InlineData("light", "Light")]
    [InlineData("Dark", "Dark")]
    [InlineData("DARK", "Dark")]
    [InlineData("Sepia", "System")]
    [InlineData("midnight", "System")]
    public void NormalizeTheme_RoundTripsKnownValues_AndFallsBackToSystem(string? input, string expected)
    {
        Assert.Equal(expected, SettingsStore.NormalizeTheme(input));
    }

    [Fact]
    public void ToElementTheme_MapsSystemLightDark()
    {
        Assert.Equal(ElementTheme.Default, SettingsStore.ToElementTheme("System"));
        Assert.Equal(ElementTheme.Light, SettingsStore.ToElementTheme("Light"));
        Assert.Equal(ElementTheme.Dark, SettingsStore.ToElementTheme("Dark"));

        // Unknown/blank values follow the system theme.
        Assert.Equal(ElementTheme.Default, SettingsStore.ToElementTheme("sepia"));
        Assert.Equal(ElementTheme.Default, SettingsStore.ToElementTheme(null));
    }

    [Fact]
    public void Load_UnknownTheme_NormalizesToSystem()
    {
        File.WriteAllText(_path, """{"Theme":"midnight"}""");
        Assert.Equal("System", new SettingsStore(_path).Load().Theme);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsNonSecretPreferences()
    {
        var store = new SettingsStore(_path);
        store.Settings.SelectedProvider = "groq";
        store.Settings.SetModelId("groq", "openai/gpt-oss-120b");
        store.Settings.SetModelId("gemini", "gemini-3.8-flash");
        store.Settings.Theme = "Dark";
        store.Settings.HasCompletedStartGuide = true;
        store.Settings.Shortcut = "Ctrl+Shift+Space";
        store.Settings.OpenAtLogin = true;
        store.Settings.VoiceEnabled = true;
        store.Settings.VoiceShortcut = "Ctrl+Shift+V";
        store.Settings.SpeakReplies = SpeakRepliesMode.Off;
        store.Settings.UpdateManifestUrl = "https://example.com/custom-latest.json";

        store.Save();

        var reloaded = new SettingsStore(_path);
        var loaded = reloaded.Load();

        Assert.Equal("groq", loaded.SelectedProvider);
        Assert.Equal("openai/gpt-oss-120b", loaded.GetModelId("groq"));
        Assert.Equal("gemini-3.8-flash", loaded.GetModelId("gemini"));
        Assert.Equal("Dark", loaded.Theme);
        Assert.True(loaded.HasCompletedStartGuide);
        Assert.Equal("Ctrl+Shift+Space", loaded.Shortcut);
        Assert.True(loaded.OpenAtLogin);
        Assert.True(loaded.VoiceEnabled);
        Assert.Equal("Ctrl+Shift+V", loaded.VoiceShortcut);
        Assert.Equal(SpeakRepliesMode.Off, loaded.SpeakReplies);
        Assert.Equal("https://example.com/custom-latest.json", loaded.UpdateManifestUrl);
    }

    [Fact]
    public void HasCompletedStartGuide_DefaultsFalse_AndRoundTrips()
    {
        var store = new SettingsStore(_path);
        Assert.False(store.Settings.HasCompletedStartGuide);

        store.Save();
        Assert.False(new SettingsStore(_path).Load().HasCompletedStartGuide);

        store.Settings.HasCompletedStartGuide = true;
        store.Save();
        var loaded = new SettingsStore(_path).Load();
        Assert.True(loaded.HasCompletedStartGuide);
    }

    [Fact]
    public void SpeakReplies_RoundTrips_AndNormalizesUnknownValues()
    {
        var store = new SettingsStore(_path);
        Assert.Equal(SpeakRepliesMode.WhenSpokenTo, store.Settings.SpeakReplies);

        store.Settings.SpeakReplies = SpeakRepliesMode.Always;
        store.Save();
        Assert.Equal(SpeakRepliesMode.Always, new SettingsStore(_path).Load().SpeakReplies);

        store.Settings.SpeakReplies = SpeakRepliesMode.Off;
        store.Save();
        Assert.Equal(SpeakRepliesMode.Off, new SettingsStore(_path).Load().SpeakReplies);

        var raw = File.ReadAllText(_path).Replace(
            "\"Off\"",
            "\"shout\"",
            StringComparison.Ordinal);
        File.WriteAllText(_path, raw);
        Assert.Equal(SpeakRepliesMode.WhenSpokenTo, new SettingsStore(_path).Load().SpeakReplies);
    }

    [Theory]
    [InlineData("openrouter")]
    [InlineData("nemotron")]
    [InlineData("free-auto")]
    public void Load_LegacyProvider_MigratesToGemini_AndDropsUnknownModelKeys(string legacy)
    {
        File.WriteAllText(
            _path,
            "{\"SelectedProvider\":\"" + legacy +
            "\",\"ModelIds\":{\"" + legacy + "\":\"legacy/model\",\"gemini\":\"gemini-3.8-flash\"}}");

        var loaded = new SettingsStore(_path).Load();

        Assert.Equal("gemini", loaded.SelectedProvider);
        Assert.False(loaded.ModelIds.ContainsKey(legacy));
        Assert.Equal("gemini-3.8-flash", loaded.GetModelId("gemini"));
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
                "AllowCrossProviderFallback",
                "HasCompletedStartGuide",
                "ModelIds",
                "OpenAtLogin",
                "SelectedProvider",
                "Shortcut",
                "SpeakReplies",
                "Theme",
                "ThinkingLevel",
                "UpdateManifestUrl",
                "VoiceEnabled",
                "VoiceShortcut"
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
        Assert.Equal("Ctrl+Alt+V", defaults.VoiceShortcut);

        File.WriteAllText(_path, "{ not valid json");
        var malformed = new SettingsStore(_path).Load();
        Assert.Equal("gemini", malformed.SelectedProvider);
        Assert.Equal("gemini-3.8-flash", malformed.GetModelId("gemini"));
    }
}
