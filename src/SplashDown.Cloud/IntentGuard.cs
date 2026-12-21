using System.Globalization;
using System.Text.Json;
using SplashDown.Core.Models;

namespace SplashDown.Cloud;

/// <summary>
/// Deterministic guardrails applied to every provider response before an
/// ActionIntent can leave the Cloud layer. This is not the safety policy; it
/// only rejects obviously unsafe shapes (shell actions, raw coordinates and
/// targets that are not in the grounding map).
/// </summary>
internal static class IntentGuard
{
    private static readonly HashSet<string> ShellActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "run_shell",
        "shell",
        "execute_command",
        "powershell",
        "cmd",
        "terminal"
    };

    private static readonly HashSet<string> ElementActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "click_element",
        "type_text"
    };

    public static ActionIntent CreateNoop()
    {
        return new ActionIntent
        {
            ActionType = "noop",
            Target = string.Empty,
            Parameters = new Dictionary<string, string>()
        };
    }

    /// <summary>
    /// Parses a structured plan. Accepts an <c>intents</c> envelope, a bare
    /// intent object, or an intent array. Throws <see cref="CloudPlannerException"/>
    /// when nothing safe can be parsed so the router can fall back.
    /// </summary>
    public static IReadOnlyList<ActionIntent> ParseIntents(
        string? payload,
        IReadOnlyList<UIElement> grounding)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new CloudPlannerException("Planner response was empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            throw new CloudPlannerException("Planner returned malformed JSON.", ex);
        }

        using (document)
        {
            var intents = new List<ActionIntent>();
            foreach (var candidate in EnumerateCandidates(document.RootElement))
            {
                var intent = TryReadIntent(candidate, grounding);
                if (intent is not null)
                {
                    intents.Add(intent);
                }
            }

            if (intents.Count == 0)
            {
                throw new CloudPlannerException("Planner returned no safe intents.");
            }

            return intents;
        }
    }

    public static bool TryGetPropertyIgnoreCase(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    public static string? ReadStringProperty(JsonElement element, string propertyName)
    {
        return TryGetPropertyIgnoreCase(element, propertyName, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static IEnumerable<JsonElement> EnumerateCandidates(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        if (TryGetPropertyIgnoreCase(root, "intents", out var intents) &&
            intents.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in intents.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        if (TryGetPropertyIgnoreCase(root, "actionType", out _))
        {
            yield return root;
        }
    }

    private static ActionIntent? TryReadIntent(JsonElement element, IReadOnlyList<UIElement> grounding)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var actionType = ReadStringProperty(element, "actionType")?.Trim() ?? string.Empty;
        if (actionType.Length == 0 || ShellActionTypes.Contains(actionType))
        {
            return null;
        }

        var target = ReadStringProperty(element, "target")?.Trim() ?? string.Empty;
        if (LooksLikeRawCoordinates(target))
        {
            return null;
        }

        if (ElementActionTypes.Contains(actionType) &&
            !grounding.Any(elementInMap =>
                string.Equals(elementInMap.Id, target, StringComparison.Ordinal)))
        {
            return null;
        }

        return new ActionIntent
        {
            ActionType = actionType,
            Target = target,
            Parameters = ReadParameters(element)
        };
    }

    private static Dictionary<string, string> ReadParameters(JsonElement intent)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!TryGetPropertyIgnoreCase(intent, "parameters", out var parametersElement))
        {
            return parameters;
        }

        if (parametersElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in parametersElement.EnumerateObject())
            {
                parameters[property.Name] = JsonValueToString(property.Value);
            }

            return parameters;
        }

        if (parametersElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in parametersElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = ReadStringProperty(item, "name")?.Trim();
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                parameters[name] = TryGetPropertyIgnoreCase(item, "value", out var value)
                    ? JsonValueToString(value)
                    : string.Empty;
            }
        }

        return parameters;
    }

    private static string JsonValueToString(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            _ => value.GetRawText()
        };
    }

    private static bool LooksLikeRawCoordinates(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var trimmed = target.Trim();
        if (trimmed.StartsWith('(') && trimmed.EndsWith(')'))
        {
            trimmed = trimmed[1..^1];
        }

        var parts = trimmed.Split(',');
        return parts.Length == 2 &&
               double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _) &&
               double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }
}
