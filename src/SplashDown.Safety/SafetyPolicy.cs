using System.Text.RegularExpressions;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Safety;

public partial class SafetyPolicy : ISafetyPolicy
{
    private const string FormatKeyword = "format";

    private static readonly string[] BlockedKeywords =
    [
        "diskpart",
        "shutdown",
        "reg delete",
        "drop database",
        "rm -rf"
    ];

    // "format" is a common word ("cbse format", "format paragraph",
    // "formatting"). Only actual disk-format commands, format executable/script
    // names, or an exact "format" target/action stay catastrophic.
    private static readonly Regex FormatCommandRegex = new(
        @"\bformat(?:\s+[a-z]:|\s+/|-volume\b|\.(?:exe|com|bat|cmd|ps1|vbs|scr|lnk)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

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
        "transfer",
        "leave",
        "quit",
        "discard",
        "sign out",
        "log out",
        "end call",
        "hang up",
        "leave meeting",
        "leave site",
        "end quiz",
        "end test",
        "end exam",
        "finish quiz",
        "finish test",
        "finish attempt",
        "submit quiz",
        "submit test",
        "submit exam"
    ];

    /// <summary>
    /// Text visible on screen that marks an active confirmation/exit dialog.
    /// While one is up, any click or Enter/Space press must be confirmed first:
    /// the intent target is often an opaque id ("uia-12") for these popups.
    /// </summary>
    private static readonly string[] DialogIndicators =
    [
        "are you sure",
        "leave site",
        "leave this page",
        "leave meeting",
        "changes you made may not be saved",
        "unsaved changes",
        "end call",
        "discard changes"
    ];

    private static readonly string[] ScriptExtensions =
    [
        ".ps1",
        ".bat",
        ".cmd",
        ".vbs"
    ];

    /// <summary>
    /// Executables, installers, scripts and shortcuts opened via open_file
    /// must always be user-confirmed, never silently launched.
    /// </summary>
    private static readonly string[] OpenFileConfirmationExtensions =
    [
        ".exe",
        ".msi",
        ".bat",
        ".cmd",
        ".ps1",
        ".vbs",
        ".js",
        ".scr",
        ".lnk",
        ".reg"
    ];

    // Whole-word matching: "rd" must match "rd c:\temp" but never "coords",
    // "word", "world", "order" or "record". Underscores count as word
    // characters, so identifiers like "click_coords" never match.
    private static readonly Regex ConfirmationRegex = BuildConfirmationRegex();

    // Whole-word close phrases: "close window" matches "Close Window Button"
    // but never "closet", "enclose" or "disclose".
    private static readonly Regex CloseLabelRegex = new(
        @"(?<![A-Za-z0-9_])(?:close\s+(?:window|tab|call|meeting))(?![A-Za-z0-9_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> CloseShortcutCombos = new(StringComparer.Ordinal)
    {
        "alt+f4",
        "ctrl+w",
        "ctrl+shift+w"
    };

    private static readonly HashSet<string> VettedSystemPowerActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "lock",
        "sleep",
        "restart",
        "shutdown"
    };

    public PolicyResult Evaluate(ActionIntent intent)
    {
        return Evaluate(intent, resolvedTargetName: null, visibleTextHints: null);
    }

    /// <summary>
    /// Context-aware evaluation: the resolved UIA element name for an opaque
    /// intent target and the visible on-screen text hints (element names) are
    /// scanned in addition to the raw intent fields.
    /// </summary>
    public PolicyResult Evaluate(
        ActionIntent intent,
        string? resolvedTargetName,
        IReadOnlyList<string>? visibleTextHints = null)
    {
        ArgumentNullException.ThrowIfNull(intent);

        // 0. Vetted Windows power actions are confirmation-gated, never
        // allowed outright. "shutdown" stays a blocked keyword for every other
        // action type and for any non-vetted field.
        if (string.Equals(
                intent.ActionType?.Trim(),
                "system_power",
                StringComparison.OrdinalIgnoreCase))
        {
            return EvaluateSystemPower(intent, resolvedTargetName);
        }

        // 1. Blocked keywords. Conservative substring scan across every field,
        // including ActionType: a blocked action must fail closed.
        if (string.Equals(intent.ActionType?.Trim(), FormatKeyword, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(intent.Target?.Trim(), FormatKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return BlockedKeyword(FormatKeyword);
        }

        foreach (var value in GetSearchableStrings(intent, includeActionType: true))
        {
            if (TryFindBlockedKeyword(value, out var keyword))
            {
                return BlockedKeyword(keyword);
            }
        }

        // 1b. The resolved element label can carry a catastrophic word even
        // when the intent target is an opaque id like "uia-12".
        if (!string.IsNullOrWhiteSpace(resolvedTargetName))
        {
            if (TryFindBlockedKeyword(resolvedTargetName, out var keyword))
            {
                return new PolicyResult
                {
                    Decision = PolicyDecision.Blocked,
                    Reason = $"Blocked due to prohibited keyword '{keyword}' in '{resolvedTargetName}'."
                };
            }
        }

        // 1c. Open-file safety: executable/installer/script/shortcut
        // extensions always require explicit confirmation, even inside the
        // vetted user folders.
        if (string.Equals(
                intent.ActionType?.Trim(),
                "open_file",
                StringComparison.OrdinalIgnoreCase))
        {
            var openPath = (GetParameter(intent.Parameters, "path") ?? intent.Target ?? string.Empty).Trim();
            foreach (var extension in OpenFileConfirmationExtensions)
            {
                if (openPath.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    return new PolicyResult
                    {
                        Decision = PolicyDecision.NeedsConfirmation,
                        Reason = $"Requires confirmation before opening '{extension}' files."
                    };
                }
            }
        }

        // 2. An active confirmation/leave dialog makes any click or
        // Enter/Space press sensitive, even a coordinate click with no target.
        if (IsClickOrActivationPress(intent) && HasActiveDialogIndicator(visibleTextHints))
        {
            return new PolicyResult
            {
                Decision = PolicyDecision.NeedsConfirmation,
                Reason = "A confirmation or leave dialog is on screen. Confirm before proceeding."
            };
        }

        // 2b. Window/tab close shortcuts and Close button labels.
        if (IsCloseShortcut(intent))
        {
            return new PolicyResult
            {
                Decision = PolicyDecision.NeedsConfirmation,
                Reason = "Requires confirmation before closing a window or tab."
            };
        }

        if (IsClickActionType(intent.ActionType) && IsCloseLabel(resolvedTargetName))
        {
            return new PolicyResult
            {
                Decision = PolicyDecision.NeedsConfirmation,
                Reason = "Requires confirmation before clicking Close."
            };
        }

        // 3. Needs confirmation. ActionType is intentionally excluded: it is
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

        if (!string.IsNullOrWhiteSpace(resolvedTargetName) &&
            ConfirmationRegex.IsMatch(resolvedTargetName))
        {
            return new PolicyResult
            {
                Decision = PolicyDecision.NeedsConfirmation,
                Reason = $"Requires confirmation due to sensitive keyword in '{resolvedTargetName}'."
            };
        }

        // 4. Needs confirmation for script extensions or .exe with extra arguments in parameter values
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

        // 5. Allowed
        return new PolicyResult
        {
            Decision = PolicyDecision.Allowed,
            Reason = "Action passed safety policy."
        };
    }

    private static PolicyResult EvaluateSystemPower(ActionIntent intent, string? resolvedTargetName)
    {
        var paramAction = GetParameter(intent.Parameters, "action")?.Trim();
        var targetAction = intent.Target?.Trim();
        if (!string.IsNullOrEmpty(paramAction) &&
            !string.IsNullOrEmpty(targetAction) &&
            !string.Equals(paramAction, targetAction, StringComparison.OrdinalIgnoreCase))
        {
            return new PolicyResult
            {
                Decision = PolicyDecision.Blocked,
                Reason = "Blocked: system power target and action parameter disagree."
            };
        }

        var action = (string.IsNullOrEmpty(paramAction) ? targetAction : paramAction)
            ?.ToLowerInvariant() ?? string.Empty;
        if (!VettedSystemPowerActions.Contains(action))
        {
            return new PolicyResult
            {
                Decision = PolicyDecision.Blocked,
                Reason = $"Blocked: unsupported system power action '{action}'."
            };
        }

        // Scan every field except the single vetted action value itself.
        if (TryFindBlockedKeyword(intent.ActionType, out var keyword))
        {
            return BlockedKeyword(keyword);
        }

        if (!string.Equals(targetAction, action, StringComparison.OrdinalIgnoreCase) &&
            TryFindBlockedKeyword(intent.Target, out keyword))
        {
            return BlockedKeyword(keyword);
        }

        if (intent.Parameters is not null)
        {
            foreach (var pair in intent.Parameters)
            {
                if (TryFindBlockedKeyword(pair.Key, out keyword))
                {
                    return BlockedKeyword(keyword);
                }

                if (!string.Equals(pair.Key, "action", StringComparison.OrdinalIgnoreCase) &&
                    TryFindBlockedKeyword(pair.Value, out keyword))
                {
                    return BlockedKeyword(keyword);
                }
            }
        }

        if (TryFindBlockedKeyword(resolvedTargetName, out keyword))
        {
            return new PolicyResult
            {
                Decision = PolicyDecision.Blocked,
                Reason = $"Blocked due to prohibited keyword '{keyword}' in '{resolvedTargetName}'."
            };
        }

        return new PolicyResult
        {
            Decision = PolicyDecision.NeedsConfirmation,
            Reason = $"Confirm Windows action: {action}?"
        };
    }

    private static PolicyResult BlockedKeyword(string keyword)
    {
        return new PolicyResult
        {
            Decision = PolicyDecision.Blocked,
            Reason = $"Blocked due to prohibited keyword '{keyword}'."
        };
    }

    private static bool TryFindBlockedKeyword(string? value, out string keyword)
    {
        keyword = string.Empty;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var candidate in BlockedKeywords)
        {
            if (value.Contains(candidate, StringComparison.OrdinalIgnoreCase))
            {
                keyword = candidate;
                return true;
            }
        }

        if (FormatCommandRegex.IsMatch(value))
        {
            keyword = FormatKeyword;
            return true;
        }

        return false;
    }

    private static bool IsClickOrActivationPress(ActionIntent intent)
    {
        var action = intent.ActionType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (action.Contains("click", StringComparison.Ordinal) ||
            action.Contains("toggle", StringComparison.Ordinal) ||
            action.Contains("check", StringComparison.Ordinal))
        {
            return true;
        }

        if (action == "key_combo")
        {
            var keys = GetParameter(intent.Parameters, "keys") ?? intent.Target ?? string.Empty;
            var tokens = keys.Split(
                ['+', ',', ' '],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return tokens.Any(token =>
                token.Equals("enter", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("return", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("space", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static bool IsClickActionType(string? actionType)
    {
        return !string.IsNullOrWhiteSpace(actionType) &&
               actionType.Contains("click", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Alt+F4 / Ctrl+W / Ctrl+Shift+W close a window or tab. Key tokens are
    /// lowercased, "control" is normalized to "ctrl", and the set is sorted so
    /// "f4+alt" matches "alt+f4".
    /// </summary>
    private static bool IsCloseShortcut(ActionIntent intent)
    {
        if (!string.Equals(
                intent.ActionType?.Trim(),
                "key_combo",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rawKeys = GetParameter(intent.Parameters, "keys") ?? intent.Target ?? string.Empty;
        var tokens = rawKeys
            .ToLowerInvariant()
            .Split(
                ['+', ',', ' '],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => token == "control" ? "ctrl" : token)
            .OrderBy(token => token, StringComparer.Ordinal)
            .ToArray();
        return CloseShortcutCombos.Contains(string.Join('+', tokens));
    }

    private static bool IsCloseLabel(string? resolvedTargetName)
    {
        if (string.IsNullOrWhiteSpace(resolvedTargetName))
        {
            return false;
        }

        var label = resolvedTargetName.Trim();
        if (label.Equals("close", StringComparison.OrdinalIgnoreCase) ||
            label.Equals("close window", StringComparison.OrdinalIgnoreCase) ||
            label.Equals("close tab", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return CloseLabelRegex.IsMatch(label);
    }

    private static bool HasActiveDialogIndicator(IReadOnlyList<string>? visibleTextHints)
    {
        if (visibleTextHints is null)
        {
            return false;
        }

        foreach (var hint in visibleTextHints)
        {
            if (string.IsNullOrWhiteSpace(hint))
            {
                continue;
            }

            foreach (var indicator in DialogIndicators)
            {
                if (hint.Contains(indicator, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? GetParameter(IDictionary<string, string>? parameters, string key)
    {
        if (parameters is null)
        {
            return null;
        }

        foreach (var pair in parameters)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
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
