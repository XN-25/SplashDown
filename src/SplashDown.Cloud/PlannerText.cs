namespace SplashDown.Cloud;

/// <summary>
/// Classifies planner text so only natural-language answers reach the HUD.
/// Raw JSON (plan envelopes, bare intent arrays or JSON string literals) must
/// stay in the run log and never be shown to the user.
/// </summary>
public static class PlannerText
{
    /// <summary>
    /// True when the text looks like JSON rather than a human answer: it starts
    /// with <c>{</c>, <c>[</c> or a quote, or contains an <c>"intents"</c> key.
    /// Markdown code fences are ignored.
    /// </summary>
    public static bool LooksLikeJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = StripCodeFence(text).Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed[0] is '{' or '[' or '"')
        {
            return true;
        }

        return trimmed.Contains("\"intents\"", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("\"actionType\"", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the text is a natural-language answer that may be surfaced.
    /// </summary>
    public static bool IsAnswer(string? text)
    {
        return !string.IsNullOrWhiteSpace(text) && !LooksLikeJson(text);
    }

    /// <summary>Removes a surrounding markdown code fence, if present.</summary>
    public static string StripCodeFence(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text ?? string.Empty;
        }

        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0)
        {
            return trimmed;
        }

        var body = trimmed[(firstNewline + 1)..];
        var closingFence = body.LastIndexOf("```", StringComparison.Ordinal);
        return (closingFence >= 0 ? body[..closingFence] : body).Trim();
    }
}
