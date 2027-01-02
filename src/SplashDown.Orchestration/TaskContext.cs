using System.Text.RegularExpressions;

namespace SplashDown.Orchestration;

internal sealed record TaskChecklistItem(
    string Text,
    IReadOnlyList<string> Keywords,
    bool Completed);

internal sealed record TaskActionOutcome(
    string Action,
    string TargetOrPixelBucket,
    bool Changed,
    bool Verified,
    int StateHash);

/// <summary>Short-lived state shared by the Live steps of one user goal.</summary>
internal sealed class TaskContext
{
    public const int MaxChecklistItems = 8;
    public const int OutcomeCapacity = 6;
    public const int MaxSearchOpens = 3;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "click", "site", "page", "check", "tell", "find", "show", "into", "from",
        "with", "that", "this", "your", "here", "what", "just", "make", "please", "web",
        "and", "then", "the", "for", "to", "a", "an", "me", "it", "on", "in", "of", "due"
    };

    private static readonly Regex ClauseSplitRegex = new(
        @"\s+and\s+then\s+|\s+then\s+|,\s*then\s*|\s+and\s+|\s*->\s*|\.\s+|;\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] ActionVerbs =
    [
        "stop", "pause", "reset", "close", "save", "submit", "send", "open"
    ];

    private readonly List<TaskActionOutcome> _recentOutcomes = [];

    private TaskContext(string goal, IntPtr pinnedHwnd, string? pinnedProcessName)
    {
        Goal = goal ?? string.Empty;
        PinnedHwnd = pinnedHwnd;
        PinnedProcessName = pinnedProcessName ?? string.Empty;
        Checklist = SeedChecklist(Goal);
        DestinationKeywords = ExtractKeywords(Checklist.LastOrDefault()?.Text ?? Goal);
    }

    public string Goal { get; }
    public IntPtr PinnedHwnd { get; set; }
    public string PinnedProcessName { get; set; }
    public string? CurrentUrl { get; set; }
    public List<TaskChecklistItem> Checklist { get; }
    public IReadOnlyList<string> DestinationKeywords { get; private set; }
    public bool IsModelAuthored { get; private set; }
    public HashSet<string> SearchedQueries { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int TotalSearchOpens { get; set; }
    public IReadOnlyList<TaskActionOutcome> RecentOutcomes => _recentOutcomes;
    public Dictionary<int, int> ChecklistNudgesUsed { get; } = [];
    public HashSet<int> FailedOrUnverifiedSteps { get; } = [];

    public static TaskContext Create(string goal, IntPtr pinnedHwnd, string? pinnedProcessName)
    {
        return new TaskContext(goal, pinnedHwnd, pinnedProcessName);
    }

    public string FormatChecklist()
    {
        return "Goal steps: " + string.Join(
            " | ",
            Checklist.Select(item => $"[{(item.Completed ? "x" : " ")}] {item.Text}"));
    }

    public void ReplaceChecklist(IReadOnlyList<string> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var cleaned = steps
            .Where(step => !string.IsNullOrWhiteSpace(step))
            .Select(step => step.Trim())
            .Take(MaxChecklistItems)
            .ToArray();
        Checklist.Clear();
        foreach (var step in cleaned)
        {
            Checklist.Add(new TaskChecklistItem(step, ExtractKeywords(step), false));
        }

        DestinationKeywords = ExtractKeywords(Checklist.LastOrDefault()?.Text ?? Goal);
        ChecklistNudgesUsed.Clear();
        FailedOrUnverifiedSteps.Clear();
        IsModelAuthored = true;
    }

    public string FormatActiveProgress()
    {
        if (Checklist.Count <= 1)
        {
            return string.Empty;
        }

        var currentIndex = Checklist.FindIndex(item => !item.Completed && !IsReadOrAnswerItem(item));
        if (currentIndex < 0)
        {
            currentIndex = Checklist.FindIndex(item => !item.Completed);
        }

        return string.Join(
            "\n",
            Checklist.Select((item, index) =>
                item.Completed
                    ? $"[✓] {index + 1}. {item.Text}"
                    : index == currentIndex
                        ? $"[→ CURRENT] {index + 1}. {item.Text}"
                        : $"[ ] {index + 1}. {item.Text}"));
    }

    public bool HasPendingActionSteps()
    {
        return Checklist.Count > 1 &&
               Checklist.Any(item => !item.Completed && !IsReadOrAnswerItem(item));
    }

    public void CompleteChecklistItem(int index)
    {
        if (index < 0 || index >= Checklist.Count || Checklist[index].Completed)
        {
            return;
        }

        Checklist[index] = Checklist[index] with { Completed = true };
    }

    public int FindBestActionMatchIndex(string? activeContext, out int? skippedEarlierIndex)
    {
        skippedEarlierIndex = null;
        if (string.IsNullOrWhiteSpace(activeContext))
        {
            return -1;
        }

        var firstIncompleteIndex = Checklist.FindIndex(item =>
            !item.Completed && !IsReadOrAnswerItem(item));
        if (firstIncompleteIndex < 0)
        {
            return -1;
        }

        var firstIncomplete = Checklist[firstIncompleteIndex];
        if (HasKeywordMatch(firstIncomplete, activeContext))
        {
            return firstIncompleteIndex;
        }

        var firstKeywords = new HashSet<string>(
            firstIncomplete.Keywords,
            StringComparer.OrdinalIgnoreCase);
        for (var index = firstIncompleteIndex + 1; index < Checklist.Count; index++)
        {
            var candidate = Checklist[index];
            if (candidate.Completed || IsReadOrAnswerItem(candidate))
            {
                continue;
            }

            var hasUniqueKeywordMatch = candidate.Keywords.Any(keyword =>
                !firstKeywords.Contains(keyword) &&
                activeContext.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            if (!hasUniqueKeywordMatch || !MatchesRequiredActionVerb(candidate, activeContext))
            {
                continue;
            }

            skippedEarlierIndex = firstIncompleteIndex;
            return index;
        }

        return -1;
    }

    public bool MatchesFileAgentStep(
        TaskChecklistItem item,
        bool hasOpenedPaths,
        string succeededContext)
    {
        if (item.Completed || IsReadOrAnswerItem(item) || string.IsNullOrWhiteSpace(succeededContext))
        {
            return false;
        }

        var filteredContext = string.Join(
            ' ',
            succeededContext
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 &&
                               !line.StartsWith("FAILED ", StringComparison.OrdinalIgnoreCase)));
        if (filteredContext.Length == 0)
        {
            return false;
        }

        var text = item.Text.TrimStart();
        var openOrShow = text.StartsWith("open ", StringComparison.OrdinalIgnoreCase) ||
                         text.StartsWith("show ", StringComparison.OrdinalIgnoreCase);
        if (openOrShow)
        {
            return hasOpenedPaths;
        }

        return item.Keywords.Any(keyword =>
            filteredContext.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesRequiredActionVerb(TaskChecklistItem item, string activeContext)
    {
        var text = item.Text.TrimStart();
        if (text.Length == 0)
        {
            return true;
        }

        var separator = text.IndexOfAny([' ', '\t', '\r', '\n']);
        var verb = separator >= 0 ? text[..separator] : text;
        if (!ActionVerbs.Contains(verb, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        var pattern = string.Equals(verb, "stop", StringComparison.OrdinalIgnoreCase) &&
                      text.Contains("stopwatch", StringComparison.OrdinalIgnoreCase)
            ? @"\b(?:stop|pause)\b"
            : $@"\b{Regex.Escape(verb)}\b";
        return Regex.IsMatch(
            activeContext,
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public bool HasKeywordMatch(TaskChecklistItem item, string? activeContext)
    {
        if (item.Keywords.Count == 0 || string.IsNullOrWhiteSpace(activeContext))
        {
            return false;
        }

        return item.Keywords.Any(keyword =>
            activeContext.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsReadOrAnswerItem(TaskChecklistItem item)
    {
        var text = item.Text.TrimStart();
        return text.StartsWith("read ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("tell ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("summarize ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("explain ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("describe ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("what ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("confirm", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("verify", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("make sure", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDestinationItem(TaskChecklistItem item)
    {
        var text = item.Text.TrimStart();
        return text.StartsWith("open ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("go to ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("navigate to ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("visit ", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("switch to ", StringComparison.OrdinalIgnoreCase);
    }

    public string? FindStrategyHint(string action, string targetOrPixelBucket)
    {
        for (var index = _recentOutcomes.Count - 1; index >= 0; index--)
        {
            var outcome = _recentOutcomes[index];
            if (string.Equals(outcome.Action, action, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(outcome.TargetOrPixelBucket, targetOrPixelBucket, StringComparison.OrdinalIgnoreCase) &&
                (!outcome.Changed || !outcome.Verified))
            {
                return "Previous attempt on this target caused no change — try find_ui, scroll, coordinates, or a different control.";
            }
        }

        return null;
    }

    public void RecordOutcome(TaskActionOutcome outcome)
    {
        _recentOutcomes.Add(outcome);
        if (_recentOutcomes.Count > OutcomeCapacity)
        {
            _recentOutcomes.RemoveAt(0);
        }
    }

    private static List<TaskChecklistItem> SeedChecklist(string goal)
    {
        var clauses = ClauseSplitRegex.Split(goal.Trim())
            .Select(clause => clause.Trim().Trim(',', '.', ';'))
            .Where(clause => clause.Length > 0)
            .Take(MaxChecklistItems)
            .ToArray();
        if (clauses.Length == 0)
        {
            clauses = [goal.Trim()];
        }

        return clauses
            .Select(text => new TaskChecklistItem(text, ExtractKeywords(text), false))
            .ToList();
    }

    private static IReadOnlyList<string> ExtractKeywords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        return Regex.Matches(text, @"[\p{L}\p{N}]{4,}", RegexOptions.CultureInvariant)
            .Select(match => match.Value)
            .Where(word => !StopWords.Contains(word))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
