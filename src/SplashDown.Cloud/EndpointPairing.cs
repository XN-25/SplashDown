namespace SplashDown.Cloud;

/// <summary>
/// Prevents cross-sending: a provider's model id can only travel to that
/// provider's host. Gemini ids are plain names; Groq uses vendor-prefixed
/// slugs.
/// </summary>
public static class EndpointPairing
{
    public const string HydrogenModel = "gemini-4-hydrogen";
    public const string GroqModel = "openai/gpt-oss-120b";
    public const string QwenModel = "qwen/qwen3.8-27b";

    private static readonly Dictionary<string, string> Hosts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["gemini"] = "generativelanguage.googleapis.com",
            ["groq"] = "api.groq.com"
        };

    public static string? ExpectedHost(string providerId)
    {
        return Hosts.TryGetValue(providerId?.Trim() ?? string.Empty, out var host)
            ? host
            : null;
    }

    public static void Validate(
        string providerId,
        ProviderEndpoint endpoint,
        bool isRescueModel = false)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        var expected = ExpectedHost(providerId);
        if (expected is null)
        {
            return;
        }

        Uri uri;
        try
        {
            uri = new Uri(endpoint.BaseUrl, UriKind.Absolute);
        }
        catch (UriFormatException ex)
        {
            throw new ArgumentException(
                $"Provider '{providerId}' has an invalid base url.",
                nameof(endpoint),
                ex);
        }

        if (!string.Equals(uri.Host, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Provider '{providerId}' must use host '{expected}', not '{uri.Host}'.",
                nameof(endpoint));
        }

        var model = endpoint.Model?.Trim() ?? string.Empty;
        if (model.Length == 0)
        {
            return;
        }

        if (isRescueModel)
        {
            // Hydrogen is allowed only through the rescue planner, on the
            // Gemini host, and never in the normal provider rotation.
            if (!string.Equals(providerId, "gemini", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(model, HydrogenModel, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Rescue planner must use Gemini model '{HydrogenModel}'.",
                    nameof(endpoint));
            }
        }
        else if (string.Equals(model, HydrogenModel, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Model '{HydrogenModel}' is rescue-only and cannot be used in the planner rotation.",
                nameof(endpoint));
        }

        if (!string.Equals(providerId, "groq", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(model, GroqModel, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(model, QwenModel, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                $"Groq model '{model}' can only be sent to provider 'groq'.",
                nameof(endpoint));
        }

        if (string.Equals(providerId, "gemini", StringComparison.OrdinalIgnoreCase) &&
            model.Contains('/', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Gemini model '{model}' looks like a vendor-prefixed gateway slug and cannot be sent to Gemini.",
                nameof(endpoint));
        }

        if (!string.Equals(providerId, "gemini", StringComparison.OrdinalIgnoreCase) &&
            IsGeminiNativeModel(model) &&
            !model.Contains('/', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Model '{model}' is a Gemini-native id and cannot be sent to '{providerId}'.",
                nameof(endpoint));
        }
    }

    /// <summary>
    /// Direct Gemini-host model families: Gemini and Gemma. Vendor-prefixed
    /// gateway slugs (for example <c>google/gemma-4-31b-it:free</c>) are not
    /// native ids and are handled by the slash rule instead.
    /// </summary>
    private static bool IsGeminiNativeModel(string model)
    {
        return model.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) ||
               model.StartsWith("gemma-", StringComparison.OrdinalIgnoreCase);
    }
}
