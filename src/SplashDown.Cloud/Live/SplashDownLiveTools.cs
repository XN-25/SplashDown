using System.Globalization;
using System.Text.Json;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Live;

public enum LiveToolActionKind
{
    ExecuteIntent,
    ConsultPlanner,
    Done,
    CannotDo,
    Invalid
}

/// <summary>
/// Normalized result of mapping one Live function call onto the safe action
/// catalog (or a head/terminal control tool).
/// </summary>
public sealed record LiveToolAction(
    LiveToolActionKind Kind,
    ActionIntent? Intent = null,
    string? Text = null,
    string? Error = null);

/// <summary>
/// Hybrid actor tool surface: the Live model drives the desktop one safe step
/// at a time and can consult the deeper REST planner when needed.
/// </summary>
public static class SplashDownLiveTools
{
    public static string BuildHybridSystemInstruction()
    {
        return
            "You drive a Windows desktop app through safe tools, one step at a time, while looking at the captured target window. " +
            "All coordinates (x, y, fromX, fromY, toX, toY) MUST be normalized 0.0 to 1.0 relative to the captured window. " +
            "After every action tool you receive a fresh screenshot of the window and MUST visually verify on that screenshot that the user's goal actually succeeded before calling done(summary). " +
            "If a keyboard shortcut like F11 did not change the screen, look at the screenshot and click the actual on-screen UI control (for example the video player's fullscreen icon) instead. " +
            "Call consult_planner(question) if the UI is complex, an action failed verification, or you need the deeper planner's full UI element map. " +
            "Call done(summary) when the user's goal is complete, or cannot_do(reason) if it is impossible or unsafe. " +
            "Never emit shell scripts or raw system commands.";
    }

    public static IReadOnlyList<LiveFunctionDeclaration> CreateHybridTools()
    {
        return
        [
            new LiveFunctionDeclaration(
                "click_element",
                "Click a UI element from the element map.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        target = new { type = "string" },
                        x = new { type = "number" },
                        y = new { type = "number" }
                    },
                    required = new[] { "target" }
                }),
            new LiveFunctionDeclaration(
                "click_coords",
                "Click normalized coordinates inside the captured window.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        x = new { type = "number" },
                        y = new { type = "number" }
                    },
                    required = new[] { "x", "y" }
                }),
            new LiveFunctionDeclaration(
                "type_text",
                "Type text into the focused control or the given element.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        text = new { type = "string" },
                        target = new { type = "string" }
                    },
                    required = new[] { "text" }
                }),
            new LiveFunctionDeclaration(
                "key_combo",
                "Press a key combination such as enter, ctrl+s or alt+tab.",
                new
                {
                    type = "object",
                    properties = new { keys = new { type = "string" } },
                    required = new[] { "keys" }
                }),
            new LiveFunctionDeclaration(
                "scroll",
                "Scroll the window in a direction.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        direction = new { type = "string" },
                        amount = new { type = "integer" }
                    },
                    required = new[] { "direction" }
                }),
            new LiveFunctionDeclaration(
                "drag",
                "Drag between normalized points.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        fromX = new { type = "number" },
                        fromY = new { type = "number" },
                        toX = new { type = "number" },
                        toY = new { type = "number" },
                        steps = new { type = "integer" }
                    },
                    required = new[] { "fromX", "fromY", "toX", "toY" }
                }),
            new LiveFunctionDeclaration(
                "launch_app",
                "Launch a vetted application.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        app = new { type = "string" },
                        args = new { type = "string" }
                    },
                    required = new[] { "app" }
                }),
            new LiveFunctionDeclaration(
                "open_url",
                "Open an http(s) URL in the default browser.",
                new
                {
                    type = "object",
                    properties = new { url = new { type = "string" } },
                    required = new[] { "url" }
                }),
            new LiveFunctionDeclaration(
                "consult_planner",
                "Ask the deeper REST planner for help with the current screen.",
                new
                {
                    type = "object",
                    properties = new { question = new { type = "string" } },
                    required = new[] { "question" }
                }),
            new LiveFunctionDeclaration(
                "done",
                "Finish because the user's goal is complete.",
                new
                {
                    type = "object",
                    properties = new { summary = new { type = "string" } },
                    required = new[] { "summary" }
                }),
            new LiveFunctionDeclaration(
                "cannot_do",
                "Finish because the goal is impossible or unsafe.",
                new
                {
                    type = "object",
                    properties = new { reason = new { type = "string" } },
                    required = new[] { "reason" }
                })
        ];
    }

    public static LiveToolAction MapToolCall(LiveToolCall call)
    {
        if (call is null)
        {
            return Invalid("Missing tool call.");
        }

        var name = call.Name?.Trim().ToLowerInvariant() ?? string.Empty;
        var args = call.Args;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);

        switch (name)
        {
            case "click_element":
            {
                if (!TryString(args, "target", out var target))
                {
                    return Invalid("click_element requires target.");
                }

                const string coordError =
                    "x and y must both be normalized floats in 0.0..1.0; " +
                    "omit both to click by element target name/id.";

                var hasXProperty = TryGetProperty(args, "x", out _);
                var hasYProperty = TryGetProperty(args, "y", out _);
                if (hasXProperty != hasYProperty)
                {
                    return Invalid(coordError);
                }

                if (hasXProperty)
                {
                    if (!TryNormalizedCoordinate(args, "x", out var x) ||
                        !TryNormalizedCoordinate(args, "y", out var y))
                    {
                        return Invalid(coordError);
                    }

                    parameters["x"] = Format(x);
                    parameters["y"] = Format(y);
                }

                return Intent("click_element", target, parameters);
            }

            case "click_coords":
            {
                if (!TryDouble(args, "x", out var x) || !TryDouble(args, "y", out var y))
                {
                    return Invalid("click_coords requires x and y.");
                }

                parameters["x"] = Format(x);
                parameters["y"] = Format(y);
                return Intent("click_coords", string.Empty, parameters);
            }

            case "type_text":
            {
                if (!TryString(args, "text", out var text))
                {
                    return Invalid("type_text requires text.");
                }

                var target = TryString(args, "target", out var t) ? t : string.Empty;
                parameters["text"] = text;
                return Intent("type_text", target, parameters);
            }

            case "key_combo":
            {
                if (!TryString(args, "keys", out var keys))
                {
                    return Invalid("key_combo requires keys.");
                }

                parameters["keys"] = keys;
                return Intent("key_combo", string.Empty, parameters);
            }

            case "scroll":
            {
                if (!TryString(args, "direction", out var direction))
                {
                    return Invalid("scroll requires direction.");
                }

                parameters["direction"] = direction;
                if (TryInteger(args, "amount", out var amount))
                {
                    parameters["amount"] = amount.ToString(CultureInfo.InvariantCulture);
                }

                return Intent("scroll", string.Empty, parameters);
            }

            case "drag":
            {
                if (!TryDouble(args, "fromX", out var fromX) ||
                    !TryDouble(args, "fromY", out var fromY) ||
                    !TryDouble(args, "toX", out var toX) ||
                    !TryDouble(args, "toY", out var toY))
                {
                    return Invalid("drag requires fromX, fromY, toX and toY.");
                }

                parameters["fromX"] = Format(fromX);
                parameters["fromY"] = Format(fromY);
                parameters["toX"] = Format(toX);
                parameters["toY"] = Format(toY);
                if (TryInteger(args, "steps", out var steps))
                {
                    parameters["steps"] = steps.ToString(CultureInfo.InvariantCulture);
                }

                return Intent("drag", string.Empty, parameters);
            }

            case "launch_app":
            {
                if (!TryString(args, "app", out var app))
                {
                    return Invalid("launch_app requires app.");
                }

                if (TryString(args, "args", out var appArgs))
                {
                    parameters["args"] = appArgs;
                }

                return Intent("launch_app", app, parameters);
            }

            case "open_url":
            {
                if (!TryString(args, "url", out var url))
                {
                    return Invalid("open_url requires url.");
                }

                return Intent("open_url", url, parameters);
            }

            case "consult_planner":
            {
                return TryString(args, "question", out var question)
                    ? new LiveToolAction(LiveToolActionKind.ConsultPlanner, Text: question)
                    : Invalid("consult_planner requires question.");
            }

            case "done":
            {
                return TryString(args, "summary", out var summary)
                    ? new LiveToolAction(LiveToolActionKind.Done, Text: summary)
                    : Invalid("done requires summary.");
            }

            case "cannot_do":
            {
                return TryString(args, "reason", out var reason)
                    ? new LiveToolAction(LiveToolActionKind.CannotDo, Text: reason)
                    : Invalid("cannot_do requires reason.");
            }

            default:
                return Invalid($"Unknown tool '{call.Name}'.");
        }
    }

    private static LiveToolAction Intent(
        string actionType,
        string target,
        Dictionary<string, string> parameters)
    {
        return new LiveToolAction(
            LiveToolActionKind.ExecuteIntent,
            new ActionIntent
            {
                ActionType = actionType,
                Target = target,
                Parameters = parameters
            });
    }

    private static LiveToolAction Invalid(string error)
    {
        return new LiveToolAction(LiveToolActionKind.Invalid, Error: error);
    }

    private static string Format(double value)
    {
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static bool TryString(JsonElement args, string name, out string value)
    {
        value = string.Empty;
        if (args.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(args, name, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString()?.Trim() ?? string.Empty;
        return value.Length > 0;
    }

    private static bool TryDouble(JsonElement args, string name, out double value)
    {
        value = 0;
        if (args.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(args, name, out var property))
        {
            return false;
        }

        double number;
        if (property.ValueKind == JsonValueKind.Number)
        {
            if (!property.TryGetDouble(out number))
            {
                return false;
            }
        }
        else if (property.ValueKind == JsonValueKind.String)
        {
            if (!double.TryParse(
                    property.GetString(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out number))
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        value = SafeJson.Finite(number);
        return true;
    }

    private static bool TryNormalizedCoordinate(JsonElement args, string name, out double value)
    {
        value = 0;
        if (args.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(args, name, out var property))
        {
            return false;
        }

        double number;
        if (property.ValueKind == JsonValueKind.Number)
        {
            if (!property.TryGetDouble(out number))
            {
                return false;
            }
        }
        else if (property.ValueKind == JsonValueKind.String)
        {
            if (!double.TryParse(
                    property.GetString(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out number))
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        if (!double.IsFinite(number) || number < 0.0 || number > 1.0)
        {
            return false;
        }

        value = number;
        return true;
    }

    private static bool TryInteger(JsonElement args, string name, out int value)
    {
        value = 0;
        if (!TryDouble(args, name, out var number))
        {
            return false;
        }

        value = (int)Math.Round(number, MidpointRounding.AwayFromZero);
        return true;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}
