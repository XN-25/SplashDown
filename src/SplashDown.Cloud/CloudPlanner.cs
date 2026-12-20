using System.Globalization;
using System.Text.Json;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud;

public sealed class CloudPlanner : ICloudPlanner
{
    private const string PlannerInstructions =
        "You are SplashDown's cloud planner. " +
        "Return ONLY a JSON ActionIntent with this exact shape: " +
        "{\"actionType\":\"click_element\",\"target\":\"<element Id>\",\"parameters\":{}}. " +
        "The target must be an element Id from the UI element map. " +
        "Never return raw screen coordinates. Never return shell commands or shell text. " +
        "Do not include markdown fences, commentary, or any other text.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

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

    private readonly ICloudTransport _transport;

    public CloudPlanner(ICloudTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
    {
        return PlanAsync(userCommand, context, CancellationToken.None);
    }

    public async Task<ActionIntent> PlanAsync(
        string userCommand,
        List<UIElement> context,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userCommand);
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(userCommand))
        {
            throw new ArgumentException("User command must not be empty.", nameof(userCommand));
        }

        var requestBody = BuildRequestBody(userCommand, context);

        string responseText;
        try
        {
            responseText = await _transport.SendAsync(requestBody, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return CreateNoop();
        }

        return TryParseActionIntent(responseText, context) ?? CreateNoop();
    }

    private static string BuildRequestBody(string userCommand, List<UIElement> context)
    {
        var elementMap = context.Select(element => new
        {
            element.Id,
            element.Name,
            element.ControlType,
            element.BoundingBox
        }).ToList();

        var elementMapJson = JsonSerializer.Serialize(elementMap, JsonOptions);
        var userText = $"User command: {userCommand}\nUI element map: {elementMapJson}";

        var payload = new
        {
            systemInstruction = new
            {
                parts = new[] { new { text = PlannerInstructions } }
            },
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text = userText } }
                }
            },
            generationConfig = new
            {
                responseMimeType = "application/json",
                temperature = 0
            }
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private static ActionIntent? TryParseActionIntent(string? responseText, List<UIElement> context)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return null;
        }

        ActionIntent? intent;
        try
        {
            intent = JsonSerializer.Deserialize<ActionIntent>(responseText, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (intent is null || string.IsNullOrWhiteSpace(intent.ActionType))
        {
            return null;
        }

        var actionType = intent.ActionType.Trim();
        if (ShellActionTypes.Contains(actionType))
        {
            return null;
        }

        var target = intent.Target?.Trim() ?? string.Empty;
        if (LooksLikeRawCoordinates(target))
        {
            return null;
        }

        if (ElementActionTypes.Contains(actionType) &&
            !context.Any(element => string.Equals(element.Id, target, StringComparison.Ordinal)))
        {
            return null;
        }

        var parameters = intent.Parameters is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(intent.Parameters);

        return new ActionIntent
        {
            ActionType = actionType,
            Target = target,
            Parameters = parameters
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

    private static ActionIntent CreateNoop()
    {
        return new ActionIntent
        {
            ActionType = "noop",
            Target = string.Empty,
            Parameters = new Dictionary<string, string>()
        };
    }
}
