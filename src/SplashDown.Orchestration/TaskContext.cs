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
    public const int MaxChecklistItems = 4;
    public const int OutcomeCapacity = 6;
    public const int MaxSearchOpens = 3;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "click", "site", "page", "check", "tell", "find", "show", "into", "from",
        "with", "that", "this", "your", "here", "what", "just", "make", "please", "web",
        "and", "then", "the", "for", "to", "a", "an", "me", "it", "on", "in", "of", "due"
    };

    private static readonly Regex ClauseSplitRegex = new(
        @"\s+and\s+then\s+|\s+then\s+|,\s*then\s*|\s+and\s+|\s*->\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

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
    public IReadOnlyList<string> DestinationKeywords { get; }
    public HashSet<string> SearchedQueries { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int TotalSearchOpens { get; set; }
    public IReadOnlyList<TaskActionOutcome> RecentOutcomes => _recentOutcomes;
    public Dictionary<int, int> ChecklistNudgesUsed { get; } = [];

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

    public void CompleteChecklistItem(int index)
    {
        if (index < 0 || index >= Checklist.Count || Checklist[index].Completed)
        {
            return;
        }

        Checklist[index] = Checklist[index] with { Completed = true };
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
