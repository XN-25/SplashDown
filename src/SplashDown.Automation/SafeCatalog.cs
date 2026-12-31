using System.Globalization;
using System.Text.RegularExpressions;
using SplashDown.Core.Models;

namespace SplashDown.Automation;

public enum SafeCommandKind
{
    LaunchApp,
    OpenUrl,
    WebSearch,
    DocInsert,
    FileOp,
    UiClick,
    UiType,
    Scroll,
    Drag,
    KeyCombo,
    SystemPower,
    OpenFile,
    Hover,
    FocusWindow
}

/// <summary>
/// A fully validated, structured command. Every field is data only: no field
/// holds a shell string and no execution path concatenates one.
/// </summary>
public sealed record SafeCommand
{
    public SafeCommandKind Kind { get; init; }

    // LaunchApp
    public string App { get; init; } = string.Empty;
    public IReadOnlyList<string> Args { get; init; } = Array.Empty<string>();

    // OpenUrl / WebSearch
    public string Url { get; init; } = string.Empty;
    public string Query { get; init; } = string.Empty;

    // DocInsert / UiType
    public string Text { get; init; } = string.Empty;

    /// <summary>UiType only: select-all before pasting (search/address bars).</summary>
    public bool ReplaceExisting { get; init; }

    // FileOp
    public string FileOperation { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public string Destination { get; init; } = string.Empty;

    // UiClick
    public string ElementId { get; init; } = string.Empty;
    public bool HasCanvasCoords { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public int ClickCount { get; init; } = 1;

    // Scroll
    public string Direction { get; init; } = string.Empty;
    public int Amount { get; init; }

    // Drag (canvas-normalized 0..1)
    public double FromX { get; init; }
    public double FromY { get; init; }
    public double ToX { get; init; }
    public double ToY { get; init; }
    public int Steps { get; init; }

    // KeyCombo
    public IReadOnlyList<string> Keys { get; init; } = Array.Empty<string>();

    // SystemPower: lock, sleep, restart, or shutdown.
    public string SystemPowerAction { get; init; } = string.Empty;
}

/// <summary>
/// The only route from an <see cref="ActionIntent"/> to an executable
/// <see cref="SafeCommand"/>. Unknown, dangerous or malformed intents fail
/// closed. The catalog never builds shell text; enforcement uses fixed
/// templates, argument arrays and allowlists.
/// </summary>
public sealed class SafeCatalog
{
    private static readonly HashSet<string> FileOperations = new(StringComparer.OrdinalIgnoreCase)
    {
        "delete",
        "mkdir",
        "copy",
        "move",
        "rename"
    };

    private static readonly HashSet<string> ScrollDirections = new(StringComparer.OrdinalIgnoreCase)
    {
        "up",
        "down",
        "left",
        "right"
    };

    private static readonly HashSet<string> SystemPowerActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "lock",
        "sleep",
        "restart",
        "shutdown"
    };

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ctrl", "control", "alt", "shift", "win",
        "enter", "return", "tab", "esc", "escape", "space", "backspace", "delete", "insert",
        "up", "down", "left", "right", "home", "end", "pageup", "pagedown",
        "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9", "f10", "f11", "f12",
        "a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l", "m",
        "n", "o", "p", "q", "r", "s", "t", "u", "v", "w", "x", "y", "z",
        "0", "1", "2", "3", "4", "5", "6", "7", "8", "9"
    };

    private static readonly Regex ShellMetacharacters = new(@"[;&|<>^`$(){}\[\]\\]", RegexOptions.Compiled);
    private static readonly Regex ControlCharacters = new(@"[\x00-\x1F\x7F]", RegexOptions.Compiled);
    private static readonly Regex AppPathPattern = new(@"^[A-Za-z0-9 ._:\-/\\]+$", RegexOptions.Compiled);
    private static readonly Regex PathForbiddenCharacters = new(@"[;&|<>^`$%!*?\x00-\x1F\x7F]", RegexOptions.Compiled);
    private static readonly Regex FocusWindowTokenPattern = new(@"^[A-Za-z0-9][A-Za-z0-9 ._-]{0,79}$", RegexOptions.Compiled);
    private static readonly Dictionary<string, string> BuiltInAppUris = new(StringComparer.OrdinalIgnoreCase)
    {
        ["clock"] = "ms-clock:",
        ["stopwatch"] = "ms-clock:",
        ["timer"] = "ms-clock:",
        ["alarms"] = "ms-clock:",
        ["alarms & clock"] = "ms-clock:",
        ["settings"] = "ms-settings:",
        ["store"] = "ms-windows-store:",
        ["camera"] = "microsoft.windows.camera:",
        ["photos"] = "ms-photos:"
    };

    public bool TryResolve(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        if (intent is null || string.IsNullOrWhiteSpace(intent.ActionType))
        {
            return false;
        }

        var actionType = intent.ActionType.Trim().ToLowerInvariant();

        switch (actionType)
        {
            case "launch_app":
                return TryResolveLaunch(intent, out command);
            case "open_url":
                return TryResolveOpenUrl(intent, out command);
            case "web_search":
                return TryResolveWebSearch(intent, out command);
            case "doc_insert":
                return TryResolveDocInsert(intent, out command);
            case "file_op":
                return TryResolveFileOp(intent, out command);
            case "click_element":
                return TryResolveClickElement(intent, out command);
            case "hover":
                return TryResolveHover(intent, out command);
            case "click_coords":
            case "vision_click":
                return TryResolveVisionClick(intent, out command);
            case "type_text":
            case "type_at_coords":
                return TryResolveTypeText(intent, out command);
            case "scroll":
                return TryResolveScroll(intent, out command);
            case "drag":
                return TryResolveDrag(intent, out command);
            case "key_combo":
                return TryResolveKeyCombo(intent, out command);
            case "system_power":
                return TryResolveSystemPower(intent, out command);
            case "open_file":
                return TryResolveOpenFile(intent, out command);
            case "focus_window":
                return TryResolveFocusWindow(intent, out command);
            default:
                // run_shell / shell / powershell / cmd / terminal / anything
                // unknown fails closed.
                return false;
        }
    }

    private static bool TryResolveLaunch(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var app = (GetParam(intent, "app") ?? intent.Target ?? string.Empty).Trim();
        var isBuiltInUri = BuiltInAppUris.TryGetValue(app, out var appUri);
        if (isBuiltInUri)
        {
            if (!string.IsNullOrWhiteSpace(GetParam(intent, "args")))
            {
                return false;
            }

            app = appUri!;
        }

        if (!IsValidAppName(app))
        {
            return false;
        }

        var args = new List<string>();
        var rawArgs = GetParam(intent, "args");
        if (!string.IsNullOrWhiteSpace(rawArgs))
        {
            var tokens = rawArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length > 32)
            {
                return false;
            }

            foreach (var token in tokens)
            {
                if (!IsValidArgument(token))
                {
                    return false;
                }

                args.Add(token);
            }
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.LaunchApp,
            App = app,
            Args = args
        };
        return true;
    }

    private static bool TryResolveFocusWindow(ActionIntent intent, out SafeCommand command)
    {
        command = null!;
        var app = (GetParam(intent, "app") ?? intent.Target ?? string.Empty).Trim();
        if (!FocusWindowTokenPattern.IsMatch(app) || ControlCharacters.IsMatch(app))
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.FocusWindow,
            App = app
        };
        return true;
    }

    private static bool TryResolveOpenUrl(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var url = (GetParam(intent, "url") ?? intent.Target ?? string.Empty).Trim();
        if (url.Length == 0 || url.Length > 2048)
        {
            return false;
        }

        if (ControlCharacters.IsMatch(url) || url.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.OpenUrl,
            Url = uri.AbsoluteUri
        };
        return true;
    }

    private static bool TryResolveWebSearch(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var query = (GetParam(intent, "query") ?? intent.Target ?? string.Empty).Trim();
        if (query.Length == 0 || query.Length > 500 || ControlCharacters.IsMatch(query))
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.WebSearch,
            Query = query
        };
        return true;
    }

    private static bool TryResolveDocInsert(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var text = GetParam(intent, "text") ?? intent.Target ?? string.Empty;
        if (text.Length == 0 || text.Length > 8000 || text.Contains('\0'))
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.DocInsert,
            Text = text
        };
        return true;
    }

    private static bool TryResolveFileOp(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var op = (GetParam(intent, "op") ?? string.Empty).Trim();
        if (!FileOperations.Contains(op))
        {
            return false;
        }

        var path = (GetParam(intent, "path") ?? intent.Target ?? string.Empty).Trim();
        if (!IsValidFilePath(path))
        {
            return false;
        }

        var destination = (GetParam(intent, "destination") ?? string.Empty).Trim();
        var needsDestination = op.Equals("copy", StringComparison.OrdinalIgnoreCase) ||
                               op.Equals("move", StringComparison.OrdinalIgnoreCase) ||
                               op.Equals("rename", StringComparison.OrdinalIgnoreCase);
        if (needsDestination && !IsValidFilePath(destination))
        {
            return false;
        }

        if (!needsDestination && destination.Length > 0 && !IsValidFilePath(destination))
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.FileOp,
            FileOperation = op.ToLowerInvariant(),
            FilePath = path,
            Destination = destination
        };
        return true;
    }

    private static bool TryResolveClickElement(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var elementId = (intent.Target ?? string.Empty).Trim();
        if (elementId.Length > 0 && !IsValidElementId(elementId))
        {
            return false;
        }

        var hasCoords = TryReadNormalizedPoint(intent, "x", "y", out var x, out var y);
        if (elementId.Length == 0 && !hasCoords)
        {
            return false;
        }

        if ((GetParam(intent, "x") is not null || GetParam(intent, "y") is not null) && !hasCoords)
        {
            return false;
        }

        if (!TryReadClickCount(intent, out var clickCount))
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.UiClick,
            ElementId = elementId,
            HasCanvasCoords = hasCoords,
            X = hasCoords ? x : 0,
            Y = hasCoords ? y : 0,
            ClickCount = clickCount
        };
        return true;
    }

    private static bool TryResolveHover(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var elementId = (intent.Target ?? string.Empty).Trim();
        if (elementId.Length > 0 && !IsValidElementId(elementId))
        {
            return false;
        }

        var hasX = GetParam(intent, "x") is not null;
        var hasY = GetParam(intent, "y") is not null;
        var hasCoords = false;
        double x = 0;
        double y = 0;
        if (hasX || hasY)
        {
            if (!hasX || !hasY || !TryReadNormalizedPoint(intent, "x", "y", out x, out y))
            {
                return false;
            }

            hasCoords = true;
        }

        if (elementId.Length == 0 && !hasCoords)
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.Hover,
            ElementId = elementId,
            HasCanvasCoords = hasCoords,
            X = hasCoords ? x : 0,
            Y = hasCoords ? y : 0
        };
        return true;
    }

    private static bool TryResolveVisionClick(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        if (!TryReadNormalizedPoint(intent, "x", "y", out var x, out var y))
        {
            return false;
        }

        if (!TryReadClickCount(intent, out var clickCount))
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.UiClick,
            HasCanvasCoords = true,
            X = x,
            Y = y,
            ClickCount = clickCount
        };
        return true;
    }

    private static bool TryResolveOpenFile(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var path = (GetParam(intent, "path") ?? intent.Target ?? string.Empty).Trim();
        if (!IsVettedOpenFilePath(path))
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.OpenFile,
            FilePath = path
        };
        return true;
    }

    private static bool TryResolveTypeText(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var text = GetParam(intent, "text") ?? intent.Target ?? string.Empty;
        if (text.Length == 0 || text.Length > 8000 || text.Contains('\0'))
        {
            return false;
        }

        var hasX = GetParam(intent, "x") is not null;
        var hasY = GetParam(intent, "y") is not null;
        var requiresCoords = string.Equals(
            intent.ActionType?.Trim(),
            "type_at_coords",
            StringComparison.OrdinalIgnoreCase);
        if (!hasX && !hasY && requiresCoords)
        {
            return false;
        }

        var hasCoords = false;
        double x = 0;
        double y = 0;
        if (hasX || hasY)
        {
            if (!hasX || !hasY || !TryReadNormalizedPoint(intent, "x", "y", out x, out y))
            {
                return false;
            }

            hasCoords = true;
        }

        var replaceExisting = false;
        var rawReplace = GetParam(intent, "replace");
        if (!string.IsNullOrWhiteSpace(rawReplace) &&
            !bool.TryParse(rawReplace.Trim(), out replaceExisting))
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.UiType,
            Text = text,
            ReplaceExisting = replaceExisting,
            ElementId = (intent.Target ?? string.Empty).Trim(),
            HasCanvasCoords = hasCoords,
            X = hasCoords ? x : 0,
            Y = hasCoords ? y : 0
        };
        return true;
    }

    private static bool TryResolveScroll(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var direction = (GetParam(intent, "direction") ?? intent.Target ?? string.Empty).Trim();
        if (!ScrollDirections.Contains(direction))
        {
            return false;
        }

        var amount = 3;
        var rawAmount = GetParam(intent, "amount");
        if (!string.IsNullOrWhiteSpace(rawAmount))
        {
            if (!int.TryParse(rawAmount, NumberStyles.Integer, CultureInfo.InvariantCulture, out amount))
            {
                return false;
            }
        }

        if (amount < 1 || amount > 1000)
        {
            return false;
        }

        // Values 1..12 are wheel notches used directly. Values above 12 are
        // treated as pixel deltas: Win32 wheel input fires in multiples of
        // WHEEL_DELTA (120), so a model sending pixels (e.g. 500 or 999)
        // would otherwise blast hundreds of notches past the target. Convert
        // pixels to notches and clamp to a sane range.
        if (amount > 12)
        {
            amount = Math.Clamp((int)Math.Round(amount / 100.0), 1, 8);
        }

        var hasX = GetParam(intent, "x") is not null;
        var hasY = GetParam(intent, "y") is not null;
        var hasCoords = false;
        double x = 0;
        double y = 0;
        if (hasX || hasY)
        {
            if (!hasX || !hasY || !TryReadNormalizedPoint(intent, "x", "y", out x, out y))
            {
                return false;
            }

            hasCoords = true;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.Scroll,
            Direction = direction.ToLowerInvariant(),
            Amount = amount,
            HasCanvasCoords = hasCoords,
            X = hasCoords ? x : 0,
            Y = hasCoords ? y : 0
        };
        return true;
    }

    private static bool TryResolveDrag(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        if (!TryParseNormalized(GetParam(intent, "fromX"), out var fromX) ||
            !TryParseNormalized(GetParam(intent, "fromY"), out var fromY) ||
            !TryParseNormalized(GetParam(intent, "toX"), out var toX) ||
            !TryParseNormalized(GetParam(intent, "toY"), out var toY))
        {
            return false;
        }

        var steps = 8;
        var rawSteps = GetParam(intent, "steps");
        if (!string.IsNullOrWhiteSpace(rawSteps))
        {
            if (!int.TryParse(rawSteps, NumberStyles.Integer, CultureInfo.InvariantCulture, out steps))
            {
                return false;
            }
        }

        if (steps < 2 || steps > 128)
        {
            return false;
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.Drag,
            FromX = fromX,
            FromY = fromY,
            ToX = toX,
            ToY = toY,
            Steps = steps
        };
        return true;
    }

    private static bool TryResolveKeyCombo(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var raw = (GetParam(intent, "keys") ?? intent.Target ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return false;
        }

        var keys = raw
            .Split(['+', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (keys.Count == 0 || keys.Count > 5)
        {
            return false;
        }

        foreach (var key in keys)
        {
            if (!AllowedKeys.Contains(key))
            {
                return false;
            }
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.KeyCombo,
            Keys = keys
        };
        return true;
    }

    private static bool TryResolveSystemPower(ActionIntent intent, out SafeCommand command)
    {
        command = null!;

        var paramAction = GetParam(intent, "action")?.Trim();
        var targetAction = intent.Target?.Trim();

        // Both fields are accepted, but if both are present they must agree.
        if (!string.IsNullOrEmpty(paramAction) &&
            !string.IsNullOrEmpty(targetAction) &&
            !string.Equals(paramAction, targetAction, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var action = (string.IsNullOrEmpty(paramAction) ? targetAction : paramAction)
            ?.ToLowerInvariant() ?? string.Empty;
        if (!SystemPowerActions.Contains(action))
        {
            return false;
        }

        // Only the single vetted action field is allowed; any extra parameter
        // fails closed.
        if (intent.Parameters is not null)
        {
            foreach (var key in intent.Parameters.Keys)
            {
                if (!string.Equals(key, "action", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        command = new SafeCommand
        {
            Kind = SafeCommandKind.SystemPower,
            SystemPowerAction = action
        };
        return true;
    }

    private static bool IsValidAppName(string app)
    {
        if (app.Length == 0 || app.Length > 260)
        {
            return false;
        }

        if (app.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        // Bare executable names must not contain whitespace ("cmd /c ...");
        // spaces are only accepted inside a rooted path such as
        // "C:\Program Files\App\app.exe".
        var hasWhitespace = app.Any(char.IsWhiteSpace);
        if (hasWhitespace && !Path.IsPathFullyQualified(app))
        {
            return false;
        }

        return AppPathPattern.IsMatch(app);
    }

    private static bool IsValidArgument(string argument)
    {
        return argument.Length > 0 &&
               argument.Length <= 512 &&
               !ControlCharacters.IsMatch(argument) &&
               !ShellMetacharacters.IsMatch(argument);
    }

    private static bool IsValidFilePath(string path)
    {
        if (path.Length == 0 || path.Length > 260)
        {
            return false;
        }

        if (PathForbiddenCharacters.IsMatch(path))
        {
            return false;
        }

        try
        {
            return Path.IsPathFullyQualified(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// OpenFile is stricter than generic FileOp: the file must live strictly
    /// inside one of the user's Downloads/Documents/Desktop/Pictures folders.
    /// </summary>
    private static bool IsVettedOpenFilePath(string path)
    {
        if (path.Length == 0 ||
            path.Length > 260 ||
            path.Contains("..", StringComparison.Ordinal) ||
            !IsValidFilePath(path))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException
                                       or NotSupportedException
                                       or PathTooLongException
                                       or System.Security.SecurityException)
        {
            return false;
        }

        foreach (var root in GetVettedUserFolderRoots())
        {
            var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
            if (normalizedRoot.Length == 0)
            {
                continue;
            }

            var prefix = normalizedRoot + Path.DirectorySeparatorChar;
            if (fullPath.Length > prefix.Length &&
                fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> GetVettedUserFolderRoots()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            yield return Path.Combine(profile, "Downloads");
        }

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(documents))
        {
            yield return documents;
        }

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop))
        {
            yield return desktop;
        }

        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (!string.IsNullOrWhiteSpace(pictures))
        {
            yield return pictures;
        }
    }

    private static bool TryReadClickCount(ActionIntent intent, out int clickCount)
    {
        clickCount = 1;
        var raw = GetParam(intent, "count");
        if (raw is null)
        {
            return true;
        }

        var trimmed = raw.Trim();
        if (trimmed == "1")
        {
            clickCount = 1;
            return true;
        }

        if (trimmed == "2")
        {
            clickCount = 2;
            return true;
        }

        return false;
    }

    private static bool IsValidElementId(string elementId)
    {
        return elementId.Length <= 128 &&
               !ControlCharacters.IsMatch(elementId) &&
               !ShellMetacharacters.IsMatch(elementId);
    }

    private static bool TryReadNormalizedPoint(
        ActionIntent intent,
        string xParam,
        string yParam,
        out double x,
        out double y)
    {
        x = 0;
        y = 0;

        var rawX = GetParam(intent, xParam);
        var rawY = GetParam(intent, yParam);
        if (rawX is null || rawY is null)
        {
            return false;
        }

        return TryParseNormalized(rawX, out x) && TryParseNormalized(rawY, out y);
    }

    private static bool TryParseNormalized(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        return value >= 0 && value <= 1;
    }

    private static string? GetParam(ActionIntent intent, string name)
    {
        if (intent.Parameters is null)
        {
            return null;
        }

        foreach (var pair in intent.Parameters)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }
}
