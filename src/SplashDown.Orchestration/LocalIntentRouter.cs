using System.Globalization;
using System.Text.RegularExpressions;
using SplashDown.Core.Models;

namespace SplashDown.Orchestration;

/// <summary>
/// Local-first router for a small set of complete, simple directives. Anchored
/// full matches only: anything with an extra clause, conjunction or argument
/// is rejected so it can be handled by the cloud planner.
/// </summary>
public interface ILocalIntentRouter
{
    bool TryRoute(string command, out IReadOnlyList<ActionIntent> intents);
}

public sealed class LocalIntentRouter : ILocalIntentRouter
{
    private static readonly IReadOnlyDictionary<string, string> KnownApps =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["notepad"] = "notepad.exe",
            ["calculator"] = "calc.exe",
            ["calc"] = "calc.exe",
            ["paint"] = "mspaint.exe",
            ["explorer"] = "explorer.exe",
            ["files"] = "explorer.exe",
            ["wordpad"] = "write.exe",
            ["settings"] = "ms-settings:",
        };

    private static readonly Regex ClauseSeparator = new(
        @"\b(and|then|or)\b|[,;]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex OpenAppPattern = new(
        @"^open\s+([a-z0-9][a-z0-9 ._-]*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ScrollPattern = new(
        @"^scroll\s+(up|down)(?:\s+(\d{1,4}))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ZoomPattern = new(
        @"^zoom\s+(in|out)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NextTabPattern = new(
        @"^next\s+tab$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PreviousTabPattern = new(
        @"^prev(?:ious)?\s+tab$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DoubleClickPattern = new(
        @"^double\s+click$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BoldSelectionPattern = new(
        @"^bold\s+the\s+selection$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly IReadOnlyDictionary<string, string> SystemPowerCommands =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["lock my pc"] = "lock",
            ["lock screen"] = "lock",
            ["sleep my laptop"] = "sleep",
            ["restart my pc"] = "restart",
            ["shutdown my laptop"] = "shutdown",
            ["shut down my pc"] = "shutdown"
        };

    public bool TryRoute(string command, out IReadOnlyList<ActionIntent> intents)
    {
        intents = Array.Empty<ActionIntent>();

        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var trimmed = command.Trim();
        if (trimmed.Length == 0 || ClauseSeparator.IsMatch(trimmed))
        {
            return false;
        }

        if (SystemPowerCommands.TryGetValue(trimmed, out var powerAction))
        {
            intents = new[]
            {
                new ActionIntent
                {
                    ActionType = "system_power",
                    Target = powerAction,
                    Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["action"] = powerAction
                    }
                }
            };
            return true;
        }

        var match = OpenAppPattern.Match(trimmed);
        if (match.Success)
        {
            var requestedApp = match.Groups[1].Value.Trim();
            if (!KnownApps.TryGetValue(requestedApp, out var executable))
            {
                return false;
            }

            intents = new[]
            {
                new ActionIntent
                {
                    ActionType = "launch_app",
                    Target = executable,
                    Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["app"] = executable
                    }
                }
            };
            return true;
        }

        match = ScrollPattern.Match(trimmed);
        if (match.Success)
        {
            var direction = match.Groups[1].Value.ToLowerInvariant();
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["direction"] = direction
            };

            if (match.Groups[2].Success)
            {
                if (!int.TryParse(
                        match.Groups[2].Value,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var amount) ||
                    amount < 1 ||
                    amount > 1000)
                {
                    return false;
                }

                parameters["amount"] = amount.ToString(CultureInfo.InvariantCulture);
            }

            intents = new[]
            {
                new ActionIntent
                {
                    ActionType = "scroll",
                    Target = direction,
                    Parameters = parameters
                }
            };
            return true;
        }

        match = ZoomPattern.Match(trimmed);
        if (match.Success)
        {
            var keys = match.Groups[1].Value.Equals("in", StringComparison.OrdinalIgnoreCase)
                ? "ctrl+="
                : "ctrl+-";

            intents = new[]
            {
                new ActionIntent
                {
                    ActionType = "key_combo",
                    Target = keys,
                    Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["keys"] = keys
                    }
                }
            };
            return true;
        }

        if (NextTabPattern.IsMatch(trimmed))
        {
            intents = new[]
            {
                KeyCombo("ctrl+tab")
            };
            return true;
        }

        if (PreviousTabPattern.IsMatch(trimmed))
        {
            intents = new[]
            {
                KeyCombo("ctrl+shift+tab")
            };
            return true;
        }

        if (DoubleClickPattern.IsMatch(trimmed))
        {
            intents = new[]
            {
                new ActionIntent
                {
                    ActionType = "click_element",
                    Target = string.Empty,
                    Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["x"] = "0.5",
                        ["y"] = "0.5",
                        ["count"] = "2"
                    }
                }
            };
            return true;
        }

        if (BoldSelectionPattern.IsMatch(trimmed))
        {
            intents = new[]
            {
                KeyCombo("ctrl+b")
            };
            return true;
        }

        return false;
    }

    private static ActionIntent KeyCombo(string keys)
    {
        return new ActionIntent
        {
            ActionType = "key_combo",
            Target = keys,
            Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["keys"] = keys
            }
        };
    }
}
