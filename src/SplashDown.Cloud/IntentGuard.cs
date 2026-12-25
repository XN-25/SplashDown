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

    private static readonly Dictionary<string, string> ActionTypeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hotkey"] = "key_combo",
        ["press_key"] = "key_combo",
        ["shortcut"] = "key_combo",
        ["send_key"] = "key_combo",
        ["send_keys"] = "key_combo"
    };

    private static readonly string[] KeyComboParameterAliases = ["key", "shortcut", "combo"];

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
    /// intent object, an intent array, a JSON string literal wrapping any of
    /// those, or a markdown-fenced payload. Never throws for a well-formed but
    /// unusable reply: callers decide whether the text is an answer or a
    /// failure.
    /// </summary>
    public static IReadOnlyList<ActionIntent> TryParseIntents(
        string? payload,
        IReadOnlyList<UIElement> grounding,
        out string? failureReason)
    {
        failureReason = null;
        if (string.IsNullOrWhiteSpace(payload))
        {
            failureReason = "The planner reply was empty.";
            return Array.Empty<ActionIntent>();
        }

        JsonDocument? document = null;
        try
        {
            var text = PlannerText.StripCodeFence(payload);
            for (var depth = 0; depth < 3; depth++)
            {
                document?.Dispose();
                try
                {
                    document = JsonDocument.Parse(text);
                }
                catch (JsonException)
                {
                    failureReason = "The planner reply wasn't valid JSON.";
                    return Array.Empty<ActionIntent>();
                }

                // The model may return a JSON string literal that itself
                // contains the plan ("{\"intents\":[...]}").
                if (document.RootElement.ValueKind != JsonValueKind.String)
                {
                    break;
                }

                var inner = document.RootElement.GetString();
                if (string.IsNullOrWhiteSpace(inner))
                {
                    failureReason = "The planner reply was empty.";
                    return Array.Empty<ActionIntent>();
                }

                text = PlannerText.StripCodeFence(inner);
            }

            if (document is null)
            {
                failureReason = "The planner reply was empty.";
                return Array.Empty<ActionIntent>();
            }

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
                failureReason = "The planner reply didn't contain a usable action.";
            }

            return intents;
        }
        finally
        {
            document?.Dispose();
        }
    }

    /// <summary>
    /// True only for a cleanly parsed payload whose object form carries an
    /// empty <c>intents</c> array (<c>{"intents":[]}</c>). Malformed JSON, an
    /// empty reply, a missing <c>intents</c> property and a null/non-array
    /// value are not clean empties and must keep failing as unusable replies.
    /// </summary>
    public static bool IsCleanEmptyIntents(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        JsonDocument? document = null;
        try
        {
            var text = PlannerText.StripCodeFence(payload);
            for (var depth = 0; depth < 3; depth++)
            {
                document?.Dispose();
                try
                {
                    document = JsonDocument.Parse(text);
                }
                catch (JsonException)
                {
                    return false;
                }

                if (document.RootElement.ValueKind != JsonValueKind.String)
                {
                    break;
                }

                var inner = document.RootElement.GetString();
                if (string.IsNullOrWhiteSpace(inner))
                {
                    return false;
                }

                text = PlannerText.StripCodeFence(inner);
            }

            if (document is null)
            {
                return false;
            }

            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   TryGetPropertyIgnoreCase(root, "intents", out var intents) &&
                   intents.ValueKind == JsonValueKind.Array &&
                   intents.GetArrayLength() == 0;
        }
        finally
        {
            document?.Dispose();
        }
    }

    /// <summary>
    /// Throwing wrapper over <see cref="TryParseIntents"/> for callers that
    /// require at least one safe intent.
    /// </summary>
    public static IReadOnlyList<ActionIntent> ParseIntents(
        string? payload,
        IReadOnlyList<UIElement> grounding)
    {
        var intents = TryParseIntents(payload, grounding, out var failureReason);
        if (intents.Count == 0)
        {
            throw new CloudPlannerException(failureReason ?? "Planner returned no safe intents.");
        }

        return intents;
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
                foreach (var candidate in EnumerateCandidates(item))
                {
                    yield return candidate;
                }
            }

            yield break;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        if (TryGetPropertyIgnoreCase(root, "intents", out var intents))
        {
            if (intents.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in intents.EnumerateArray())
                {
                    foreach (var candidate in EnumerateCandidates(item))
                    {
                        yield return candidate;
                    }
                }

                yield break;
            }

            if (intents.ValueKind == JsonValueKind.Object)
            {
                foreach (var candidate in EnumerateCandidates(intents))
                {
                    yield return candidate;
                }

                yield break;
            }
        }

        if (TryGetPropertyIgnoreCase(root, "actionType", out _) ||
            TryGetPropertyIgnoreCase(root, "action_type", out _) ||
            TryGetPropertyIgnoreCase(root, "action", out _))
        {
            yield return root;
            yield break;
        }

        // Provider/gateway wrappers occasionally nest the plan one level deep.
        foreach (var property in root.EnumerateObject())
        {
            if (WrapperNames.Contains(property.Name) &&
                property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                foreach (var candidate in EnumerateCandidates(property.Value))
                {
                    yield return candidate;
                }
            }
        }
    }

    private static readonly HashSet<string> WrapperNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "response",
        "plan",
        "result",
        "output",
        "data",
        "content",
        "message"
    };

    private static ActionIntent? TryReadIntent(JsonElement element, IReadOnlyList<UIElement> grounding)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var rawActionType = FirstNonEmpty(
            ReadStringProperty(element, "actionType"),
            ReadStringProperty(element, "action_type"),
            ReadStringProperty(element, "action"),
            ReadStringProperty(element, "type"));
        if (rawActionType.Length == 0 || ShellActionTypes.Contains(rawActionType))
        {
            return null;
        }

        var actionType = ActionTypeAliases.TryGetValue(rawActionType, out var canonicalActionType)
            ? canonicalActionType
            : rawActionType;

        var target = FirstNonEmpty(
            ReadStringProperty(element, "target"),
            ReadStringProperty(element, "elementId"),
            ReadStringProperty(element, "element_id"),
            ReadStringProperty(element, "element"),
            ReadStringProperty(element, "ref"),
            ReadStringProperty(element, "id"));
        if (LooksLikeRawCoordinates(target))
        {
            return null;
        }

        if (ElementActionTypes.Contains(actionType) &&
            (target.Length == 0 ||
             !grounding.Any(elementInMap =>
                 string.Equals(elementInMap.Id, target, StringComparison.Ordinal))))
        {
            return null;
        }

        var parameters = ReadParameters(element);
        if (string.Equals(actionType, "key_combo", StringComparison.OrdinalIgnoreCase))
        {
            NormalizeKeyComboParameters(element, parameters);
        }

        return new ActionIntent
        {
            ActionType = actionType,
            Target = target,
            Parameters = parameters
        };
    }

    private static void NormalizeKeyComboParameters(
        JsonElement intent,
        Dictionary<string, string> parameters)
    {
        if (HasParameter(parameters, "keys"))
        {
            return;
        }

        foreach (var alias in KeyComboParameterAliases)
        {
            var aliasKey = FindParameterKey(parameters, alias);
            if (aliasKey is not null)
            {
                parameters["keys"] = parameters[aliasKey];
                parameters.Remove(aliasKey);
                return;
            }

            if (TryGetPropertyIgnoreCase(intent, alias, out var topLevel) &&
                topLevel.ValueKind is not (JsonValueKind.Object or
                    JsonValueKind.Array or
                    JsonValueKind.Null or
                    JsonValueKind.Undefined))
            {
                parameters["keys"] = JsonValueToString(topLevel);
                return;
            }
        }
    }

    private static bool HasParameter(Dictionary<string, string> parameters, string name)
    {
        return FindParameterKey(parameters, name) is not null;
    }

    private static string? FindParameterKey(Dictionary<string, string> parameters, string name)
    {
        foreach (var key in parameters.Keys)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        return null;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return trimmed;
            }
        }

        return string.Empty;
    }

    private static Dictionary<string, string> ReadParameters(JsonElement intent)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);

        if (TryGetPropertyIgnoreCase(intent, "parameters", out var parametersElement))
        {
            if (parametersElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in parametersElement.EnumerateObject())
                {
                    parameters[property.Name] = JsonValueToString(property.Value);
                }
            }
            else if (parametersElement.ValueKind == JsonValueKind.Array)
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
        }

        // Tolerate models that put optional arguments at the intent's top level
        // instead of inside "parameters".
        foreach (var optional in OptionalParameterNames)
        {
            if (!parameters.ContainsKey(optional) &&
                TryGetPropertyIgnoreCase(intent, optional, out var value) &&
                value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined))
            {
                parameters[optional] = JsonValueToString(value);
            }
        }

        return parameters;
    }

    private static readonly string[] OptionalParameterNames =
    [
        "text",
        "value",
        "url",
        "keys"
    ];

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
