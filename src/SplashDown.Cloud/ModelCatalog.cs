namespace SplashDown.Cloud;

/// <summary>
/// Suggested FREE model ids and thinking levels per provider. The lists are
/// suggestions only: the settings UI keeps the model combo editable so exact or
/// newly released ids can always be typed in. Free slugs change over time, so
/// treat these as curated hints rather than a guarantee of zero cost.
/// </summary>
public static class ModelCatalog
{
    public const string DefaultThinkingLevel = "medium";
    public const string FreeAutoProvider = "free-auto";

    public static IReadOnlyList<string> ProviderIds { get; } =
        ["gemini", "openrouter", "nemotron", "groq"];

    private static readonly Dictionary<string, string[]> ModelsByProvider =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["gemini"] =
            [
                "gemini-3.8-flash",
                "gemini-3.5-flash-lite",
                "gemma-4-31b-it"
            ],
            ["openrouter"] =
            [
                "nvidia/nemotron-3.5-lightning:free",
                "deepseek/deepseek-v4.1-flash:free",
                "google/gemini-3.5-flash-lite:free"
            ],
            ["nemotron"] =
            [
                "nvidia/nemotron-3.5-lightning"
            ],
            ["groq"] =
            [
                "openai/gpt-oss-120b"
            ]
        };

    public static IReadOnlyList<string> ThinkingLevels { get; } =
        ["minimal", "low", "medium", "high", "xhigh"];

    public static IReadOnlyList<string> ModelsFor(string? providerId)
    {
        var normalized = Normalize(providerId);
        if (string.Equals(normalized, FreeAutoProvider, StringComparison.OrdinalIgnoreCase))
        {
            // The auto router only ever walks the curated free list.
            return ProviderIds
                .SelectMany(provider => ModelsByProvider.TryGetValue(provider, out var models)
                    ? models
                    : Array.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return ModelsByProvider.TryGetValue(normalized, out var providerModels)
            ? providerModels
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
