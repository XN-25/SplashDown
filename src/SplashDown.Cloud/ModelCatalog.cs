namespace SplashDown.Cloud;

/// <summary>
/// Suggested model ids and thinking levels per provider. The lists are
/// suggestions only: the settings UI keeps the model combo editable so exact or
/// newly released ids can always be typed in.
/// </summary>
public static class ModelCatalog
{
    public const string DefaultThinkingLevel = "medium";

    private static readonly Dictionary<string, string[]> ModelsByProvider =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["gemini"] =
            [
                "gemini-helium",
                "gemini-4-carbon",
                "gemini-4-neon",
                "gemini-4-hydrogen",
                "gemini-3.8-flash",
                "gemini-3.5-flash-lite"
            ],
            ["openrouter"] =
            [
                "google/gemini-helium",
                "nvidia/nemotron-3.5-lightning",
                "deepseek/deepseek-v4.1-flash",
                "google/gemini-3.5-flash-lite"
            ],
            ["nemotron"] =
            [
                "nvidia/nemotron-3.5-lightning",
                "nvidia/nemotron-3.5-super-vl"
            ]
        };

    public static IReadOnlyList<string> ThinkingLevels { get; } =
        ["minimal", "low", "medium", "high", "xhigh"];

    public static IReadOnlyList<string> ModelsFor(string? providerId)
    {
        return ModelsByProvider.TryGetValue(Normalize(providerId), out var models)
            ? models
            : Array.Empty<string>();
    }

    public static string DefaultModel(string? providerId)
    {
        var models = ModelsFor(providerId);
        return models.Count > 0 ? models[0] : string.Empty;
    }

    /// <summary>
    /// Whether the provider exposes a thinking/reasoning level. Gemini does;
    /// the OpenAI-compatible providers currently do not.
    /// </summary>
    public static bool SupportsThinking(string? providerId)
    {
        return string.Equals(Normalize(providerId), "gemini", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns a known level (lower-case) or the medium default.</summary>
    public static string NormalizeThinkingLevel(string? level)
    {
        var trimmed = level?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return DefaultThinkingLevel;
        }

        foreach (var known in ThinkingLevels)
        {
            if (string.Equals(known, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        return DefaultThinkingLevel;
    }

    private static string Normalize(string? providerId)
    {
        return string.IsNullOrWhiteSpace(providerId)
            ? string.Empty
            : providerId.Trim();
    }
}
