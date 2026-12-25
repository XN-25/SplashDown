using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.UI.Xaml;
using SplashDown.Cloud;
using SplashDown.Orchestration;

namespace SplashDown.App;

/// <summary>
/// Known AI provider ids and their non-secret defaults.
/// </summary>
public static class AiProviderCatalog
{
    public const string Gemini = "gemini";
    public const string Groq = "groq";

    public static IReadOnlyList<string> All { get; } = [Gemini, Groq];

    public static string Normalize(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return Gemini;
        }

        var trimmed = providerId.Trim().ToLowerInvariant();
        return All.Contains(trimmed, StringComparer.OrdinalIgnoreCase) ? trimmed : Gemini;
    }

    public static bool IsKnown(string? providerId)
    {
        return !string.IsNullOrWhiteSpace(providerId) &&
               All.Contains(providerId.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    public static string DisplayName(string? providerId)
    {
        return Normalize(providerId) switch
        {
            Groq => "Groq",
            _ => "Gemini"
        };
    }

    public static string DefaultModel(string? providerId)
    {
        return ModelCatalog.DefaultModel(Normalize(providerId));
    }

    public static bool HasDefaultModel(string? providerId)
    {
        return !string.IsNullOrWhiteSpace(DefaultModel(providerId));
    }
}

/// <summary>
/// Non-secret preferences persisted to <c>settings.json</c>. API keys must
/// never be added to this type; they live only in the OS credential vault.
/// </summary>
public sealed class AppSettings
{
    public string SelectedProvider { get; set; } = AiProviderCatalog.Gemini;

    public Dictionary<string, string> ModelIds { get; set; } = CreateDefaultModels();

    /// <summary>
    /// Reasoning/thinking level for providers that support it (Gemini).
    /// Defaults to medium; OpenAI-compatible providers ignore it.
    /// </summary>
    public string ThinkingLevel { get; set; } = ModelCatalog.DefaultThinkingLevel;

    /// <summary>
    /// When true (default), the router may fail over to other keyed providers.
    /// When false, only the selected provider is used.
    /// </summary>
    public bool AllowCrossProviderFallback { get; set; } = true;

    /// <summary>
    /// True once the user finishes the dedicated Start Guide setup flow.
    /// </summary>
    public bool HasCompletedStartGuide { get; set; }

    public string Theme { get; set; } = "System";

    public string Shortcut { get; set; } = "Ctrl+Alt+Space";

    public bool OpenAtLogin { get; set; }

    public bool VoiceEnabled { get; set; }

    public string SpeakReplies { get; set; } = SpeakRepliesMode.WhenSpokenTo;

    public string VoiceShortcut { get; set; } = "Ctrl+Alt+V";

    /// <summary>
    /// Default manifest URL for the SHA-256 verified auto-updater. Kept
    /// overridable per install; an empty string disables update checks.
    /// </summary>
    public const string DefaultUpdateManifestUrl =
        "https://github.com/XN-25/SplashDown/releases/latest/download/latest.json";

    public string UpdateManifestUrl { get; set; } = DefaultUpdateManifestUrl;

    public string GetModelId(string providerId)
    {
        var id = AiProviderCatalog.Normalize(providerId);
        return ModelIds.TryGetValue(id, out var model) && !string.IsNullOrWhiteSpace(model)
            ? model.Trim()
            : AiProviderCatalog.DefaultModel(id);
    }

    public void SetModelId(string providerId, string modelId)
    {
        var id = AiProviderCatalog.Normalize(providerId);
        if (string.IsNullOrWhiteSpace(modelId))
        {
            ModelIds.Remove(id);
            var fallback = AiProviderCatalog.DefaultModel(id);
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                ModelIds[id] = fallback;
            }

            return;
        }

        ModelIds[id] = modelId.Trim();
    }

    internal static Dictionary<string, string> CreateDefaultModels()
    {
        var models = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in AiProviderCatalog.All)
        {
            var defaultModel = AiProviderCatalog.DefaultModel(provider);
            if (!string.IsNullOrWhiteSpace(defaultModel))
            {
                models[provider] = defaultModel;
            }
        }

        return models;
    }
}

/// <summary>
/// Loads and saves non-secret preferences under
/// <c>%LOCALAPPDATA%/SplashDown/settings.json</c>. API keys are never stored
/// here.
/// </summary>
public sealed class SettingsStore
{
    public const string AppFolderName = "SplashDown";
    public const string FileName = "settings.json";
    public const string ThemeSystem = "System";
    public const string ThemeLight = "Light";
    public const string ThemeDark = "Dark";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private readonly string _path;

    public SettingsStore(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
    }

    public static string DefaultPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName,
            FileName);

    public string FilePath => _path;

    public AppSettings Settings { get; private set; } = new();

    /// <summary>
    /// Normalizes a theme name to <c>System</c>, <c>Light</c> or <c>Dark</c>.
    /// Matching is case-insensitive and unknown values fall back to System.
    /// </summary>
    public static string NormalizeTheme(string? theme)
    {
        if (string.IsNullOrWhiteSpace(theme))
        {
            return ThemeSystem;
        }

        var trimmed = theme.Trim();
        if (trimmed.Equals(ThemeLight, StringComparison.OrdinalIgnoreCase))
        {
            return ThemeLight;
        }

        if (trimmed.Equals(ThemeDark, StringComparison.OrdinalIgnoreCase))
        {
            return ThemeDark;
        }

        return ThemeSystem;
    }

    /// <summary>
    /// Maps a theme name onto the WinUI element theme used by the windows.
    /// </summary>
    public static ElementTheme ToElementTheme(string? theme)
    {
        return NormalizeTheme(theme) switch
        {
            ThemeLight => ElementTheme.Light,
            ThemeDark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
    }

    public AppSettings Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_path))
            {
                Settings = new AppSettings();
                return Settings;
            }

            try
            {
                var json = File.ReadAllText(_path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                Settings = Normalize(loaded);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Debug.WriteLine($"SplashDown settings load failed: {ex.GetType().Name}");
                Settings = new AppSettings();
            }

            return Settings;
        }
    }

    public void Save()
    {
        lock (_sync)
        {
            SaveCore(Settings);
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_sync)
        {
            Settings = Normalize(settings);
            SaveCore(Settings);
        }
    }

    private void SaveCore(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(_path, json);
    }

    private static AppSettings Normalize(AppSettings? settings)
    {
        var normalized = settings ?? new AppSettings();
        normalized.SelectedProvider = AiProviderCatalog.Normalize(normalized.SelectedProvider);

        var models = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (normalized.ModelIds is not null)
        {
            foreach (var pair in normalized.ModelIds)
            {
                if (!AiProviderCatalog.IsKnown(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                {
                    continue;
                }

                models[AiProviderCatalog.Normalize(pair.Key)] = pair.Value.Trim();
            }
        }

        foreach (var provider in AiProviderCatalog.All)
        {
            var defaultModel = AiProviderCatalog.DefaultModel(provider);
            if (!models.ContainsKey(provider) && !string.IsNullOrWhiteSpace(defaultModel))
            {
                models[provider] = defaultModel;
            }
        }

        // Migrate the removed legacy Gemini id so existing installs do not stay
        // pinned to a model that no longer exists.
        if (models.TryGetValue(AiProviderCatalog.Gemini, out var legacyGemini) &&
            string.Equals(legacyGemini, "gemini-helium", StringComparison.OrdinalIgnoreCase))
        {
            models[AiProviderCatalog.Gemini] = "gemini-3.8-flash";
        }

        normalized.ModelIds = models;
        normalized.ThinkingLevel = ModelCatalog.NormalizeThinkingLevel(normalized.ThinkingLevel);
        normalized.Theme = NormalizeTheme(normalized.Theme);
        normalized.Shortcut = string.IsNullOrWhiteSpace(normalized.Shortcut)
            ? "Ctrl+Alt+Space"
            : normalized.Shortcut.Trim();
        normalized.SpeakReplies = SpeakRepliesMode.Normalize(normalized.SpeakReplies);
        normalized.VoiceShortcut = string.IsNullOrWhiteSpace(normalized.VoiceShortcut)
            ? "Ctrl+Alt+V"
            : normalized.VoiceShortcut.Trim();
        if (normalized.UpdateManifestUrl is null)
        {
            normalized.UpdateManifestUrl = AppSettings.DefaultUpdateManifestUrl;
        }
        else
        {
            normalized.UpdateManifestUrl = normalized.UpdateManifestUrl.Trim();
        }
        return normalized;
    }
}
