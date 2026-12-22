using System.Text.RegularExpressions;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Safety;

public partial class SafetyPolicy : ISafetyPolicy
{
    private static readonly string[] BlockedKeywords =
    [
        "format",
        "diskpart",
        "shutdown",
        "reg delete",
        "drop database",
        "rm -rf"
    ];

    private static readonly string[] ConfirmationKeywords =
    [
        "del",
        "rmdir",
        "rd",
        "taskkill",
        "regedit",
        "pay",
        "checkout",
        "submit",
        "delete",
        "uninstall",
        "password",
        "bank",
        "banking",
        "transfer"
    ];

    private static readonly string[] ScriptExtensions =
    [
        ".ps1",
        ".bat",
        ".cmd",
        ".vbs"
    ];

    // Whole-word matching: "rd" must match "rd c:\temp" but never "coords",
    // "word", "world", "order" or "record". Underscores count as word
    // characters, so identifiers like "click_coords" never match.
    private static readonly Regex ConfirmationRegex = BuildConfirmationRegex();

    public PolicyResult Evaluate(ActionIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);

        // 1. Blocked keywords. Conservative substring scan across every field,
        // including ActionType: a blocked action must fail closed.
        foreach (var value in GetSearchableStrings(intent, includeActionType: true))
        {
            foreach (var keyword in BlockedKeywords)
            {
                if (value.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return new PolicyResult
                    {
                        Decision = PolicyDecision.Blocked,
                        Reason = $"Blocked due to prohibited keyword '{keyword}'."
                    };
                }
            }
        }

        // 2. Needs confirmation. ActionType is intentionally excluded: it is
        // gated by SafeCatalog, and matching it caused false positives such as
        // "click_coords" containing "rd". Targets and parameters are free text
        // and are matched on whole-word token boundaries.
        foreach (var value in GetSearchableStrings(intent, includeActionType: false))
        {
            if (ConfirmationRegex.IsMatch(value))
            {
                return new PolicyResult
                {
                    Decision = PolicyDecision.NeedsConfirmation,
                    Reason = $"Requires confirmation due to sensitive keyword in '{value}'."
                };
            }
        }

        // 3. Needs confirmation for script extensions or .exe with extra arguments in parameter values
        if (intent.Parameters is not null)
        {
            foreach (var paramValue in intent.Parameters.Values)
            {
                if (string.IsNullOrWhiteSpace(paramValue))
                {
                    continue;
                }

                var trimmed = paramValue.Trim();

                foreach (var ext in ScriptExtensions)
                {
                    if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PolicyResult
                        {
                            Decision = PolicyDecision.NeedsConfirmation,
                            Reason = $"Requires confirmation for script parameter ending in '{ext}'."
                        };
                    }
                }

                if (ExeWithArgsRegex().IsMatch(trimmed))
                {
                    return new PolicyResult
                    {
                        Decision = PolicyDecision.NeedsConfirmation,
                        Reason = "Requires confirmation for executable parameter with extra arguments."
                    };
                }
            }
        }

        // 4. Allowed
        return new PolicyResult
        {
            Decision = PolicyDecision.Allowed,
            Reason = "Action passed safety policy."
        };
    }

    private static List<string> GetSearchableStrings(ActionIntent intent, bool includeActionType)
    {
        var values = new List<string>(2 + (intent.Parameters?.Count ?? 0) * 2);

        if (includeActionType && !string.IsNullOrEmpty(intent.ActionType))
        {
            values.Add(intent.ActionType);
        }

        if (!string.IsNullOrEmpty(intent.Target))
        {
            values.Add(intent.Target);
        }

        if (intent.Parameters is not null)
        {
            foreach (var kvp in intent.Parameters)
            {
                if (!string.IsNullOrEmpty(kvp.Key))
                {
                    values.Add(kvp.Key);
                }

                if (!string.IsNullOrEmpty(kvp.Value))
                {
                    values.Add(kvp.Value);
                }
            }
        }

        return values;
    }

    private static Regex BuildConfirmationRegex()
    {
        var alternation = string.Join('|', ConfirmationKeywords.Select(Regex.Escape));
        return new Regex(
            $@"(?<![A-Za-z0-9_])(?:{alternation})(?![A-Za-z0-9_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    [GeneratedRegex(@"\.exe""?\s+\S", RegexOptions.IgnoreCase)]
    private static partial Regex ExeWithArgsRegex();
}
