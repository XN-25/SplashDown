using System.Text.Json;
using SplashDown.Core.Interfaces;
using SplashDown.Screen;

namespace SplashDown.Cloud.Decisions;

/// <summary>
/// Gemini Decision 2 visual judge over the <c>/v1beta/decisions</c> endpoint.
/// Sends an annotated evidence pack (goal, before/after screenshots) and a
/// structured question, then parses the numeric <c>noul</c> answer. Only the
/// <c>x-goog-api-key</c> header carries the key; image base64 and keys are
/// never logged. Missing keys, transport failures and malformed replies are
/// reported as <c>WasEvaluated = false</c> and never throw.
/// </summary>
public sealed class GeminiDecisionClient : IGoalJudge
{
    public const string DefaultEndpoint = "https://generativelanguage.googleapis.com/v1beta/decisions";
    public const string PrimaryModelId = "gemini-decision-2";
    public const string FallbackModelId = "gemini-decision-1";
    public const double AchievedThreshold = 0.52;
    public const string ProviderId = "gemini-decision";

    private readonly ICloudTransport _transport;
    private readonly ISecretStore? _secretStore;
    private readonly IRunLogSink? _runLog;
    private readonly Uri _endpoint;
    private readonly string _primaryModel;
    private readonly string _fallbackModel;

    public GeminiDecisionClient(
        ICloudTransport transport,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null,
        string? endpoint = null,
        string? primaryModel = null,
        string? fallbackModel = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _secretStore = secretStore;
        _runLog = runLog;
        var endpointUri = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim();
        if (!Uri.TryCreate(endpointUri, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Decision endpoint must be an absolute http(s) URL.", nameof(endpoint));
        }

        _endpoint = parsed;
        _primaryModel = string.IsNullOrWhiteSpace(primaryModel) ? PrimaryModelId : primaryModel.Trim();
        _fallbackModel = string.IsNullOrWhiteSpace(fallbackModel) ? FallbackModelId : fallbackModel.Trim();
    }

    public Uri Endpoint => _endpoint;

    public string PrimaryModel => _primaryModel;

    public string FallbackModel => _fallbackModel;

    public Task<GoalJudgment> VerifyGoalAsync(
        string goal,
        CapturedFrame before,
        CapturedFrame after,
        IReadOnlyList<string>? history,
        CancellationToken ct = default,
        string? assistantAnswer = null)
    {
        return VerifyGoalAsync(
            goal,
            before?.PngBytes ?? Array.Empty<byte>(),
            after?.PngBytes ?? Array.Empty<byte>(),
            history,
            ct,
            assistantAnswer);
    }

    public Task<GoalJudgment> VerifyGoalAsync(
        string goal,
        CapturedFrame before,
        CapturedFrame after,
        IReadOnlyList<string>? history,
        IReadOnlyList<JudgeEvidenceFrame>? milestoneFrames,
        CancellationToken ct = default,
        string? assistantAnswer = null)
    {
        return VerifyGoalAsync(
            goal,
            before?.PngBytes ?? Array.Empty<byte>(),
            after?.PngBytes ?? Array.Empty<byte>(),
            history,
            milestoneFrames,
            ct,
            assistantAnswer);
    }

    public Task<GoalJudgment> VerifyGoalAsync(
        string goal,
        byte[] beforeImage,
        byte[] afterImage,
        IReadOnlyList<string>? history,
        CancellationToken ct = default,
        string? assistantAnswer = null)
    {
        return VerifyGoalAsync(
            goal,
            beforeImage,
            afterImage,
            history,
            milestoneFrames: null,
            ct,
            assistantAnswer);
    }

    public async Task<GoalJudgment> VerifyGoalAsync(
        string goal,
        byte[] beforeImage,
        byte[] afterImage,
        IReadOnlyList<string>? history,
        IReadOnlyList<JudgeEvidenceFrame>? milestoneFrames,
        CancellationToken ct = default,
        string? assistantAnswer = null)
    {
        var answerContext = string.IsNullOrWhiteSpace(assistantAnswer)
            ? string.Empty
            : $"Assistant answer delivered to user: \"{assistantAnswer.Trim()}\"\n" +
              "For read, tell, or summarize goals, verify that the assistant answer matches the content visibly shown on the AFTER screenshot; reject answers that contradict or are not supported by the AFTER screenshot.\n";
        var prompt =
            "You are a visual goal judge for a Windows desktop assistant.\n" +
            $"User goal: {goal ?? string.Empty}\n" +
            answerContext +
            "Compare the BEFORE screenshot with the AFTER screenshot. " +
            "Decide whether the ENTIRE user goal is visibly achieved on the AFTER screenshot. " +
            "Only score high when the final result is clearly visible, not merely attempted. " +
            "For writing/typing tasks, verify the text forms a complete thought ending in punctuation (. ! ?) rather than trailing off mid-sentence onto blank space — do NOT reject simply because a zoomed or scrolled window clips lines near the window margin. " +
            "On chat/AI-chat sites like duck.ai, ChatGPT, Copilot, Slido, WhatsApp, pressing Enter/Send clears the input box and moves the message to the thread; a cleared box with the message in the thread IS submitted. " +
            "If the user asked for a specific chat, group, person, or tab by name, confirm that exact conversation/tab header is open in the main view (do NOT mark achieved just because its name appears as a preview in a sidebar while a different chat is open). " +
            "Verify the entire goal including any specific subpage, section, portal tab, or follow-up action requested — do NOT mark achieved if only a homepage, login screen, search results page, or intermediate dashboard is open when the user asked for a specific section or action inside it. " +
            "For multi-app tasks, earlier steps may have occurred in other windows now hidden behind the final window (see EARLIER WINDOW screenshots). Do NOT reject just because an earlier app like Word is now behind the final window. Note: a stopwatch/timer showing non-zero elapsed time (> 00:00) with a Start/Resume button visible IS stopped/paused.";
        var questions = new Dictionary<string, object>
        {
            ["goal_achieved"] = new
            {
                type = "noul",
                instructions =
                    "Score how completely the AFTER screenshot visually confirms the user's goal: " +
                    "1.0 = clearly and completely achieved, 0.0 = not achieved or only partially achieved."
            }
        };

        var response = await SendAsync(
                prompt,
                [(beforeImage ?? Array.Empty<byte>(), "BEFORE"),
                 (afterImage ?? Array.Empty<byte>(), "AFTER")],
                includeAfterLabel: true,
                questions,
                "verify-goal",
                ct,
                milestoneFrames)
            .ConfigureAwait(false);
        if (response is null)
        {
            return NotEvaluated("Decision Judge did not return an evaluation.");
        }

        using (response)
        {
            if (!TryReadAnswer(response.RootElement, "goal_achieved", out var answer))
            {
                return NotEvaluated("Decision Judge response did not contain goal_achieved.");
            }

            if (!TryReadNoul(answer, out var noul) && !TryReadChoiceHit(answer, out noul))
            {
                return NotEvaluated("Decision Judge response did not contain a usable noul value.");
            }

            if (!double.IsFinite(noul))
            {
                return NotEvaluated("Decision Judge returned a non-finite score.");
            }

            var achieved = noul >= AchievedThreshold;
            var confidence = TryReadNumber(answer, "confidence", out var parsedConfidence) &&
                             double.IsFinite(parsedConfidence)
                ? Math.Clamp(parsedConfidence, 0d, 1d)
                : Math.Clamp(noul, 0d, 100d);
            var reason = TryReadString(answer, "reason") ??
                         TryReadString(answer, "explanation") ??
                         TryReadString(answer, "rationale");

            _runLog?.Log(
                "judge",
                $"phase=verify-goal evaluated=true achieved={achieved} " +
                $"probability={noul:0.###} confidence={confidence:0.###}");
            return new GoalJudgment(achieved, noul, confidence, reason, WasEvaluated: true);
        }
    }

    public Task<TaskDifficulty> ClassifyDifficultyAsync(
        string goal,
        CapturedFrame frame,
        CancellationToken ct = default)
    {
        return ClassifyDifficultyAsync(
            goal,
            frame?.PngBytes ?? Array.Empty<byte>(),
            ct);
    }

    public async Task<TaskDifficulty> ClassifyDifficultyAsync(
        string goal,
        byte[] frameImage,
        CancellationToken ct = default)
    {
        var prompt =
            "Classify how difficult this Windows desktop goal is to complete from the screenshot.\n" +
            $"User goal: {goal ?? string.Empty}\n" +
            "Simple = one obvious control or short direct action. Hard = multi-step workflow, ambiguity, scrolling, or composed input.";
        var questions = new Dictionary<string, object>
        {
            ["task_difficulty"] = new
            {
                type = "choice",
                instructions = "Choose whether the task is Simple or Hard.",
                // Decisions API v1beta choice questions take a criteria map,
                // not a generateContent-style choices array.
                criteria = new Dictionary<string, string>
                {
                    [nameof(TaskDifficulty.Simple)] = "One obvious control or short direct action.",
                    [nameof(TaskDifficulty.Hard)] = "Multi-step workflow, ambiguity, scrolling, or composed input."
                }
            }
        };

        var response = await SendAsync(
                prompt,
                [(frameImage ?? Array.Empty<byte>(), "SCREEN")],
                includeAfterLabel: false,
                questions,
                "classify-difficulty",
                ct)
            .ConfigureAwait(false);
        if (response is null)
        {
            return TaskDifficulty.Simple;
        }

        using (response)
        {
            if (!TryReadAnswer(response.RootElement, "task_difficulty", out var answer))
            {
                return TaskDifficulty.Simple;
            }

            var choice = TryReadString(answer, "choice") ??
                         TryReadString(answer, "value");
            if (string.Equals(choice, nameof(TaskDifficulty.Hard), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(choice, "hard", StringComparison.OrdinalIgnoreCase))
            {
                return TaskDifficulty.Hard;
            }

            return TaskDifficulty.Simple;
        }
    }

    private async Task<JsonDocument?> SendAsync(
        string promptText,
        IReadOnlyList<(byte[] Bytes, string Label)> images,
        bool includeAfterLabel,
        IReadOnlyDictionary<string, object> questions,
        string phase,
        CancellationToken ct,
        IReadOnlyList<JudgeEvidenceFrame>? milestoneFrames = null)
    {
        ct.ThrowIfCancellationRequested();

        string? apiKey = null;
        try
        {
            apiKey = _secretStore?.GetApiKey()?.Trim();
        }
        catch (Exception ex)
        {
            _runLog?.LogException("judge", ex, $"phase={phase} key-read");
            return null;
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _runLog?.Log("judge", $"phase={phase} evaluated=false reason=missing-key");
            return null;
        }

        _runLog?.RegisterSecret(apiKey);

        var input = new List<object> { new { type = "text", text = promptText } };
        if (images.Count > 0)
        {
            var firstPart = await BuildImagePartAsync(images[0].Bytes, ct).ConfigureAwait(false);
            if (firstPart is not null)
            {
                input.Add(firstPart);
            }
        }

        // Up to two earlier-window screenshots between BEFORE and AFTER: the
        // work for multi-app goals may have happened in windows that are now
        // hidden behind the final one.
        var milestones = (milestoneFrames ?? Array.Empty<JudgeEvidenceFrame>())
            .Where(frame => frame is not null &&
                            !string.IsNullOrWhiteSpace(frame.Label) &&
                            frame.PngBytes is { Length: > 0 })
            .Take(2)
            .ToList();
        foreach (var milestone in milestones)
        {
            input.Add(new
            {
                type = "text",
                text = $"EARLIER WINDOW ({milestone.Label}):"
            });
            var milestonePart = await BuildImagePartAsync(milestone.PngBytes, ct).ConfigureAwait(false);
            if (milestonePart is not null)
            {
                input.Add(milestonePart);
            }
        }

        for (var index = 1; index < images.Count; index++)
        {
            var (bytes, _) = images[index];
            if (includeAfterLabel && index == images.Count - 1)
            {
                input.Add(new { type = "text", text = "AFTER screenshot:" });
            }

            var part = await BuildImagePartAsync(bytes, ct).ConfigureAwait(false);
            if (part is not null)
            {
                input.Add(part);
            }
        }

        var models = new List<string> { _primaryModel };
        if (!string.Equals(_fallbackModel, _primaryModel, StringComparison.OrdinalIgnoreCase))
        {
            models.Add(_fallbackModel);
        }

        for (var attempt = 0; attempt < models.Count; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var model = models[attempt];
            var body = SafeJson.Serialize(new
            {
                model,
                input,
                questions
            });
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-goog-api-key"] = apiKey
            };

            try
            {
                var responseText = await _transport
                    .SendAsync(
                        new ProviderHttpRequest(ProviderId, _endpoint, body, headers),
                        ct)
                    .ConfigureAwait(false);
                _runLog?.Log("judge", $"phase={phase} model={model} status=ok");

                if (string.IsNullOrWhiteSpace(responseText))
                {
                    return null;
                }

                try
                {
                    return JsonDocument.Parse(responseText);
                }
                catch (JsonException ex)
                {
                    _runLog?.LogException("judge", ex, $"phase={phase} model={model} parse");
                    return null;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var canFallback = attempt + 1 < models.Count && IsModelUnavailable(ex);
                _runLog?.LogException(
                    "judge",
                    ex,
                    $"phase={phase} model={model} fallback={(canFallback ? models[attempt + 1] : "none")}");
                if (!canFallback)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static async Task<object?> BuildImagePartAsync(byte[] imageBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (imageBytes is null or { Length: 0 })
        {
            return null;
        }
        var (bytes, mimeType) = await ScreenshotCompressor
            .EncodeForDecisionAsync(imageBytes, ct)
            .ConfigureAwait(false);
        return new
        {
            // Google Decisions API v1beta: image parts are snake_case with
            // inline base64 data, never Gemini generateContent inlineData.
            type = "image",
            data = Convert.ToBase64String(bytes ?? Array.Empty<byte>()),
            mime_type = mimeType,
            // Decision 2 accepts a per-image cost/quality hint; medium pairs
            // with the max-1280px quality-72 JPEG evidence encoding.
            resolution = "medium"
        };
    }

    private static bool IsModelUnavailable(Exception exception)
    {
        if (exception is CloudPlannerHttpException http)
        {
            if (http.StatusCode == 404)
            {
                return true;
            }
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message ?? string.Empty;
            if (message.Contains("404", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("unsupported model", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static GoalJudgment NotEvaluated(string reason)
    {
        return new GoalJudgment(
            Achieved: false,
            Probability: 0d,
            Confidence: 0d,
            Reason: reason,
            WasEvaluated: false);
    }

    private static bool TryReadAnswer(JsonElement root, string questionName, out JsonElement answer)
    {
        answer = default;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!TryGetPropertyIgnoreCase(root, "answers", out var answers) ||
            answers.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return TryGetPropertyIgnoreCase(answers, questionName, out answer) &&
               answer.ValueKind == JsonValueKind.Object;
    }

    private static bool TryReadNoul(JsonElement answer, out double value)
    {
        value = 0d;
        if (!TryGetPropertyIgnoreCase(answer, "noul", out var noul))
        {
            return false;
        }

        return TryReadDouble(noul, out value);
    }

    private static bool TryReadChoiceHit(JsonElement answer, out double value)
    {
        value = 0d;
        if (!TryGetPropertyIgnoreCase(answer, "achieved", out var achieved) &&
            !TryGetPropertyIgnoreCase(answer, "choice", out achieved))
        {
            return false;
        }

        if (achieved.ValueKind == JsonValueKind.True)
        {
            value = 1d;
            return true;
        }

        if (achieved.ValueKind == JsonValueKind.False)
        {
            value = 0d;
            return true;
        }

        if (achieved.ValueKind == JsonValueKind.String)
        {
            var text = achieved.GetString()?.Trim() ?? string.Empty;
            if (text.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("achieved", StringComparison.OrdinalIgnoreCase))
            {
                value = 1d;
                return true;
            }

            if (text.Equals("no", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("not achieved", StringComparison.OrdinalIgnoreCase))
            {
                value = 0d;
                return true;
            }
        }

        return false;
    }

    private static bool TryReadNumber(JsonElement element, string propertyName, out double value)
    {
        value = 0d;
        return TryGetPropertyIgnoreCase(element, propertyName, out var property) &&
               TryReadDouble(property, out value);
    }

    private static bool TryReadDouble(JsonElement element, out double value)
    {
        value = 0d;
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetDouble(out value);
            case JsonValueKind.String:
            {
                var text = element.GetString()?.Trim() ?? string.Empty;
                if (text.EndsWith('%'))
                {
                    text = text[..^1];
                }

                return double.TryParse(
                    text,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out value);
            }
            case JsonValueKind.Object:
                if (TryGetPropertyIgnoreCase(element, "value", out var inner) ||
                    TryGetPropertyIgnoreCase(element, "score", out inner) ||
                    TryGetPropertyIgnoreCase(element, "probability", out inner))
                {
                    return TryReadDouble(inner, out value);
                }

                return false;
            default:
                return false;
        }
    }

    private static string? TryReadString(JsonElement element, string propertyName)
    {
        if (TryGetPropertyIgnoreCase(element, propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String)
        {
            var value = property.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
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
