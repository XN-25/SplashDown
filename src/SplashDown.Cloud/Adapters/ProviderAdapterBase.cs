using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Shared adapter plumbing: provider identity, capability gating, grounding
/// serialization and structured-response validation. Derived adapters only own
/// their wire format.
/// </summary>
public abstract class ProviderAdapterBase : IProviderAdapter, IProviderModel
{
    protected const string SystemInstructions =
        "You are SplashDown, a computer-use agent that operates the user's desktop through structured action intents. " +
        "You receive the user's goal, the actions already completed, a UI element map (id, name, control type, bounding box) and a screenshot of the CURRENT screen annotated with numbered [tag] visual badges. " +
        "Return the NEXT 1 to 5 sequential action(s) toward the goal given the current screen and the completed-steps history; do not repeat an action already listed as completed. " +
        "The intents in one response are executed one at a time with a fresh screenshot captured before each step, so only batch steps that are low-risk and clearly sequential, and stop before any step whose outcome depends on an uncertain result. " +
        "For an actionable command you MUST return at least one concrete intent in the \"intents\" array that makes progress toward the goal; never return an empty intents array for an actionable command. " +
        "When the goal is visibly achieved (or cannot be acted on from this screen), return a short natural-language confirmation instead of more intents; a visual Judge independently verifies completion on the latest screenshot. " +
        "Each intent has actionType, target and optional parameters. target MUST be an element Id from the UI element map. click_coords with normalized x/y (0..1) is allowed as a fallback when an element Id failed or the same action repeated. " +
        "Allowed actionType values: click_element(target), click_coords(x,y), type_text(target?,text,replace?), key_combo(keys, e.g. \"alt+tab\",\"enter\",\"ctrl+s\"), scroll(direction,amount?,x?,y?), launch_app(app), open_url(url), open_file(path), focus_window(app), system_power(action: lock|sleep|restart|shutdown). " +
        "For read/review/summarize goals (for example \"open the test and tell me my scores\"), once the target content is visible on screen return a concise natural-language summary directly instead of emitting more clicks. " +
        "When the user asks a general question about content visible on screen (for example, why a method is used in a problem), answer directly from the screenshot using the answer field and an empty intents array; do not search or click unless explicitly asked. " +
        "If the user only says a greeting or asks a pure knowledge/factual question (for example \"hi\", \"what is a blackbody\", \"who is Ada Lovelace\", \"explain photosynthesis\", \"define entropy\", \"how does a compass work\") without asking you to open/search/click/type on screen, reply directly with a short natural-language answer instead of intents — NEVER click a browser search bar or navigate away from the current app/meeting to look something up unless the user explicitly asked you to \"search\" or \"google\" it, and NEVER click or type greetings into an open chat/Copilot/message box on screen. " +
        "For web searches (e.g. \"search for greenwashing\"), ALWAYS call open_url with the direct search URL (e.g. open_url(\"https://www.bing.com/search?q=greenwashing\") using + or %20 for spaces) instead of opening a browser, clicking the search bar, typing, and pressing Enter. Only type into an on-page search box if the user explicitly asked to search inside the currently open website or app. " +
        "NEVER click or type into an AI chat box (DeepSeek, ChatGPT, Copilot, Claude, Gemini, Perplexity, or duck.ai) unless the user explicitly asked you to use that assistant — never redirect the user's task into an AI chat. " +
        "Search-engine URLs (Google, Bing, DuckDuckGo, Yahoo, Brave) are limited to 2 opens in any 8 seconds: after 2 search opens, do NOT open another search tab — read the current results, scroll, call find_ui(query), or click a link already on the page instead. " +
        "Ending or submitting a quiz, test, or exam (End Quiz, End Test, End Exam, Finish Attempt, Submit Quiz/Test/Exam) requires the user's confirmation; never click it unless the user actually asked to finish or submit. " +
        "The numbered [tag] badges on the screenshot mark those same elements for visual grounding, but target always uses the element Id. " +
        "Never return shell commands or shell text; use only structured action intents. " +
        "Example: goal \"click the Save button\" with element map [{\"id\":\"btn-save\",\"name\":\"Save\",\"controlType\":\"Button\"}] -> " +
        "{\"intents\":[{\"actionType\":\"click_element\",\"target\":\"btn-save\",\"parameters\":[]}]}. " +
        "After the button is clicked, the next call includes history [\"click_element btn-save\"] and you should return a confirmation like \"Saved.\" " +
        "When what you are looking for is not immediately visible, strongly prefer using Ctrl+F on websites and documents to find it instantly, or use the site's or app's built-in search bar or scroll down to bring it into view. If an in-page or in-app search keyword yields no matches, try alternative keywords or synonyms (for in-page Ctrl+F and in-app search bars only, never browser address-bar search) to locate the target. " +
        "Modal/menu first: if a blocking popup or error dialog (OK/Cancel) or an open dropdown/file menu is visible, click its button or press esc to clear it before clicking tabs or editors underneath. " +
        "Browser select dropdowns: to pick an option from a webpage dropdown (ComboBox / select element) when popup items aren't clickable tags, NEVER click options inside the floating popup list — focus changes auto-close it before clicks land. Instead pass the select tag directly to type(tag=..., text=\"exact option text\") (or click the dropdown once and use down + enter), then inspect the updated screenshot to verify the option is selected before clicking Submit. " +
        "Replace shortcut: in Notepad and editors, use ctrl+h for Find &amp; Replace (never ctrl+r).";

    protected ProviderAdapterBase(
        string providerId,
        ProviderCapabilities capabilities,
        ICloudTransport transport,
        ProviderEndpoint endpoint,
        ISecretStore? secretStore,
        IRunLogSink? runLog = null,
        bool allowRescueModel = false)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new ArgumentException("Provider id must not be empty.", nameof(providerId));
        }

        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(endpoint);

        if (!string.Equals(providerId, endpoint.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Endpoint provider '{endpoint.ProviderId}' does not match adapter '{providerId}'.",
                nameof(endpoint));
        }

        EndpointPairing.Validate(providerId, endpoint, allowRescueModel);

        ProviderId = providerId;
        Capabilities = capabilities;
        Transport = transport;
        Endpoint = endpoint;
        SecretStore = secretStore;
        RunLog = runLog;
    }

    public string ProviderId { get; }

    public string Model => Endpoint.Model;

    /// <summary>Host this adapter is allowed to talk to (logged for proof).</summary>
    public string BaseUrlHost => new Uri(Endpoint.BaseUrl, UriKind.Absolute).Host;

    public ProviderCapabilities Capabilities { get; }

    public abstract Task<PlannerResponse> PlanAsync(PlannerRequest request, CancellationToken ct);

    protected ICloudTransport Transport { get; }

    protected ProviderEndpoint Endpoint { get; }

    protected ISecretStore? SecretStore { get; }

    protected IRunLogSink? RunLog { get; }

    /// <summary>System instructions sent by this adapter (logged with the request).</summary>
    protected virtual string AdapterSystemInstructions => SystemInstructions;

    /// <summary>User text sent by this adapter (grounding formatted per provider).</summary>
    protected virtual string BuildAdapterUserText(PlannerRequest request) => BuildUserText(request);

    protected void EnsureModelConfigured()
    {
        if (string.IsNullOrWhiteSpace(Endpoint.Model))
        {
            throw new CloudPlannerException($"{DisplayName} model is not configured.");
        }
    }

    protected void LogProviderSuccess(PlannerResponse response)
    {
        RunLog?.Log(
            $"provider:{ProviderId}",
            $"provider={ProviderId} model={Endpoint.Model} status=ok " +
            $"intents={response.Intents.Count} " +
            $"types={string.Join(',', response.Intents.Select(intent => intent.ActionType))} " +
            $"usedVideo={response.UsedVideo}");
    }

    protected void LogProviderFailure(Exception exception)
    {
        RunLog?.LogException(
            $"provider:{ProviderId}",
            exception,
            $"provider={ProviderId} model={Endpoint.Model}");
    }

    protected string DisplayName => ProviderId switch
    {
        "gemini" => "Gemini",
        "groq" => "Groq",
        _ => ProviderId
    };

    /// <summary>
    /// Reads the key at call time. A null store means the transport owns
    /// authentication (used by the legacy Gemini-only wiring); an empty key is
    /// a configuration error and never sent.
    /// </summary>
    protected string? ReadApiKey()
    {
        if (SecretStore is null)
        {
            return null;
        }

        var key = SecretStore.GetApiKey();
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    /// <summary>
    /// Capability gate: only providers that declare video support ever receive
    /// the clip. Non-Gemini adapters always drop it.
    /// </summary>
    protected byte[]? SelectVideo(PlannerRequest request)
    {
        return Capabilities.SupportsVideo ? request.VideoClip : null;
    }

    protected static void ValidateRequest(PlannerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Grounding);
        ArgumentNullException.ThrowIfNull(request.Screenshots);

        if (string.IsNullOrWhiteSpace(request.UserCommand))
        {
            throw new CloudPlannerException("User command must not be empty.");
        }
    }

    /// <summary>Hard cap on grounding elements serialized into a planner prompt.</summary>
    protected const int MaxGroundingElements = 40;

    private const int MaxGroundingNameLength = 60;

    private static readonly Regex GroundingWhitespace =
        new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> InteractiveControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button",
        "Edit",
        "Document",
        "TextBox",
        "MenuItem",
        "TabItem",
        "ComboBox",
        "CheckBox",
        "RadioButton",
        "Hyperlink",
        "Link",
        "ListItem",
        "Slider"
    };

    protected sealed record SelectedGroundingElement(
        UIElement Element,
        string Name,
        double X,
        double Y,
        double Width,
        double Height);

    protected static IReadOnlyList<SelectedGroundingElement> SelectGroundingElements(
        PlannerRequest request,
        int maxElements,
        int maxNameLength = MaxGroundingNameLength,
        bool collapseWhitespace = false,
        int normalizedDecimals = 4)
    {
        if (maxElements <= 0)
        {
            return Array.Empty<SelectedGroundingElement>();
        }

        // Keep the planner request compact: prioritize goal-matching named and
        // interactive controls, then serialize the capped normalized elements.
        var candidates = new List<(UIElement Element, string Name, int Score, int Index)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var goalTerms = Regex.Matches(request.UserCommand, @"[\p{L}\p{N}]{3,}", RegexOptions.CultureInvariant)
            .Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var sourceIndex = 0;

        foreach (var element in request.Grounding)
        {
            if (element is null)
            {
                sourceIndex++;
                continue;
            }

            var safe = SafeJson.Sanitize(element);
            var box = safe.BoundingBox;
            if (box.Width <= 0 || box.Height <= 0)
            {
                sourceIndex++;
                continue;
            }

            var name = TruncateGroundingName(safe.Name, maxNameLength, collapseWhitespace);
            if (name.Length == 0 && !IsInteractiveControlType(safe.ControlType))
            {
                sourceIndex++;
                continue;
            }

            var roundedBox = new
            {
                X = Math.Round(box.X),
                Y = Math.Round(box.Y),
                Width = Math.Round(box.Width),
                Height = Math.Round(box.Height)
            };

            var key = $"{safe.Id}\u0001{name}\u0001{safe.ControlType}\u0001" +
                      $"{roundedBox.X}\u0001{roundedBox.Y}\u0001" +
                      $"{roundedBox.Width}\u0001{roundedBox.Height}";
            if (!seen.Add(key))
            {
                sourceIndex++;
                continue;
            }

            var score = IsInteractiveControlType(safe.ControlType) ? 100 : 0;
            if (name.Length > 0)
            {
                score += 10;
                score += goalTerms.Count(term => name.Contains(term, StringComparison.OrdinalIgnoreCase)) * 200;
            }

            if (name.Length == 0 && string.Equals(
                    safe.ControlType.Replace("ControlType.", string.Empty, StringComparison.OrdinalIgnoreCase),
                    "Group",
                    StringComparison.OrdinalIgnoreCase))
            {
                score -= 1000;
            }

            candidates.Add((safe, name, score, sourceIndex++));
        }

        var hasFrame = request.FrameWidth > 0 && request.FrameHeight > 0;
        return candidates
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Index)
            .Take(maxElements)
            .Select(candidate =>
            {
                var element = candidate.Element;
                var box = element.BoundingBox;
                var x = hasFrame
                    ? NormalizeBound(box.X - request.FrameX, request.FrameWidth, normalizedDecimals)
                    : Math.Round(box.X);
                var y = hasFrame
                    ? NormalizeBound(box.Y - request.FrameY, request.FrameHeight, normalizedDecimals)
                    : Math.Round(box.Y);
                var width = hasFrame
                    ? NormalizeBound(box.Width, request.FrameWidth, normalizedDecimals)
                    : Math.Round(box.Width);
                var height = hasFrame
                    ? NormalizeBound(box.Height, request.FrameHeight, normalizedDecimals)
                    : Math.Round(box.Height);
                return new SelectedGroundingElement(element, candidate.Name, x, y, width, height);
            })
            .ToArray();
    }

    protected static string BuildUserText(PlannerRequest request)
    {
        var elementMap = SelectGroundingElements(request, MaxGroundingElements)
            .Select(item => new
            {
                item.Element.Id,
                item.Name,
                item.Element.ControlType,
                BoundingBox = new
                {
                    item.X,
                    item.Y,
                    item.Width,
                    item.Height
                }
            })
            .ToArray();

        var elementMapJson = SafeJson.Serialize(elementMap);
        var history = request.History is { Count: > 0 }
            ? string.Join("; ", request.History)
            : "(none)";
        return $"User goal: {request.UserCommand}\n" +
               $"Completed steps: {history}\n" +
               $"UI element map: {elementMapJson}";
    }

    private static double NormalizeBound(double value, int dimension, int decimals = 4)
    {
        if (!double.IsFinite(value) || dimension <= 0)
        {
            return 0d;
        }

        return Math.Round(Math.Clamp(value / dimension, 0d, 1d), decimals);
    }

    private static string TruncateGroundingName(
        string? name,
        int maxLength = MaxGroundingNameLength,
        bool collapseWhitespace = false)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim();
        if (collapseWhitespace)
        {
            trimmed = GroundingWhitespace.Replace(trimmed, " ");
        }

        return trimmed.Length <= maxLength
            ? trimmed
            : trimmed[..maxLength];
    }

    private static bool IsInteractiveControlType(string? controlType)
    {
        if (string.IsNullOrWhiteSpace(controlType))
        {
            return false;
        }

        var normalized = controlType.Trim();
        const string prefix = "ControlType.";
        if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[prefix.Length..];
        }

        return InteractiveControlTypes.Contains(normalized);
    }

    /// <summary>
    /// Logs the outgoing planner request shape for diagnostics. Screenshot
    /// bytes and API keys are never included.
    /// </summary>
    protected void LogOutgoingRequest(
        PlannerRequest request,
        string schemaShape,
        string? thinkingLevel = null)
    {
        var command = request.UserCommand ?? string.Empty;
        if (command.Length > 200)
        {
            command = command[..200] + "…";
        }

        var thinking = string.IsNullOrWhiteSpace(thinkingLevel)
            ? string.Empty
            : $" thinking_level={thinkingLevel}";

        RunLog?.Log(
            $"request:{ProviderId}",
            $"provider={ProviderId} model={Endpoint.Model}{thinking} host={BaseUrlHost} " +
            $"command=\"{command}\" grounding={request.Grounding.Count} " +
            $"screenshots={request.Screenshots.Count} screenshot=attached-bytes-omitted " +
            $"schema={schemaShape} system=\"{AdapterSystemInstructions}\"");
    }

    protected PlannerResponse ParsePlannerResponse(
        string? payload,
        PlannerRequest request,
        bool usedVideo)
    {
        var intents = IntentGuard.TryParseIntents(payload, request.Grounding, out var failureReason);
        if (intents.Count > 0)
        {
            return new PlannerResponse(intents, usedVideo, payload);
        }

        if (TryGetStructuredAnswer(payload, out var structuredAnswer))
        {
            RunLog?.Log(
                $"provider:{ProviderId}",
                $"provider={ProviderId} model={Endpoint.Model} answer chars={structuredAnswer.Length}");
            return new PlannerResponse(Array.Empty<ActionIntent>(), usedVideo, structuredAnswer);
        }

        // A natural-language reply is an answer, not a failure. Raw JSON is
        // never treated as an answer and never surfaced.
        if (PlannerText.IsAnswer(payload))
        {
            var answer = payload!.Trim();
            RunLog?.Log(
                $"provider:{ProviderId}",
                $"provider={ProviderId} model={Endpoint.Model} answer chars={answer.Length}");
            return new PlannerResponse(Array.Empty<ActionIntent>(), usedVideo, answer);
        }

        // With a forced {"intents":[...]} schema, a finished plan's only valid
        // reply may be a clean empty array. That is a healthy completion
        // signal for the Judge, not a failure: return it so the router does
        // not hop to the next provider on an otherwise successful call.
        if (IntentGuard.IsCleanEmptyIntents(payload))
        {
            RunLog?.Log(
                $"provider:{ProviderId}",
                $"provider={ProviderId} model={Endpoint.Model} empty-intents");
            return new PlannerResponse(Array.Empty<ActionIntent>(), usedVideo, payload);
        }

        // A diagnostic ping only needs a parseable HTTP 200 reply: an empty
        // plan is not an error there.
        if (request.IsDiagnosticPing)
        {
            var pingIntents = IntentGuard.TryParseIntents(payload, request.Grounding, out _);
            if (pingIntents.Count > 0 || PlannerText.IsAnswer(payload))
            {
                return new PlannerResponse(pingIntents, usedVideo, payload);
            }

            RunLog?.Log(
                $"provider:{ProviderId}",
                $"provider={ProviderId} model={Endpoint.Model} ping=connected-empty-reply");
            return new PlannerResponse(Array.Empty<ActionIntent>(), usedVideo, null);
        }

        RunLog?.Log(
            $"provider:{ProviderId}",
            $"provider={ProviderId} model={Endpoint.Model} unusable-reply " +
            $"reason=\"{failureReason}\"");
        throw new CloudPlannerException(
            failureReason ?? "The planner reply didn't contain a usable action.");
    }

    private static bool TryGetStructuredAnswer(string? payload, out string answer)
    {
        answer = string.Empty;
        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("answer", out var answerElement) ||
                answerElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            answer = answerElement.GetString()?.Trim() ?? string.Empty;
            return answer.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
