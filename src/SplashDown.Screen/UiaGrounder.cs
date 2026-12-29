using System.Security.Cryptography;
using System.Text;
using SplashDown.Core.Models;

namespace SplashDown.Screen;

/// <summary>Measurement-only UIA source: raw names, raw control types, rects.</summary>
public interface IUiaSource
{
    IReadOnlyList<UIElement> Ground(IntPtr hwnd);
}

/// <summary>
/// Raw measurement of one UIA node, including optional compact semantics
/// (HelpText and StateSummary). Kept separate from <see cref="UIElement"/> so
/// the Core model stays minimal and untouched by platform semantics.
/// </summary>
public sealed record UiaNode
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ControlType { get; init; } = string.Empty;
    public BoundingBox BoundingBox { get; init; } = new();

    /// <summary>Optional trimmed, compact UIA HelpText (capped at 45 chars).</summary>
    public string? HelpText { get; init; }

    /// <summary>Optional compact state summary (Disabled/On/Off/Expanded/Collapsed/Value).</summary>
    public string? StateSummary { get; init; }

    /// <summary>Optional trimmed UIA AcceleratorKey (capped at 24 chars).</summary>
    public string? AcceleratorKey { get; init; }

    /// <summary>Optional trimmed UIA FullDescription (cheap, best-effort).</summary>
    public string? FullDescription { get; init; }

    /// <summary>Optional trimmed LabeledBy name (cheap, best-effort).</summary>
    public string? LabeledBy { get; init; }
}

/// <summary>
/// Safe normalization helpers for optional UIA semantics captured by the
/// measurement pass. Pure and offline-testable.
/// </summary>
public static class UiaSemantics
{
    public const int MaxHelpTextLength = 45;
    public const int MaxStateSummaryLength = 25;
    public const int MaxAcceleratorKeyLength = 24;
    private const string ValuePrefix = "Value: ";

    /// <summary>
    /// Collapses whitespace, trims, and caps UIA AcceleratorKey to a compact label.
    /// Returns null for empty input.
    /// </summary>
    public static string? NormalizeAcceleratorKey(string? acceleratorKey)
    {
        var compact = CollapseWhitespace(acceleratorKey);
        if (compact.Length == 0)
        {
            return null;
        }

        return compact.Length <= MaxAcceleratorKeyLength
            ? compact
            : compact[..MaxAcceleratorKeyLength].TrimEnd();
    }

    /// <summary>
    /// Collapses whitespace, trims, and caps UIA HelpText to a compact label.
    /// Returns null for empty input.
    /// </summary>
    public static string? NormalizeHelpText(string? helpText)
    {
        var compact = CollapseWhitespace(helpText);
        if (compact.Length == 0)
        {
            return null;
        }

        return compact.Length <= MaxHelpTextLength
            ? compact
            : compact[..MaxHelpTextLength].TrimEnd();
    }

    /// <summary>
    /// Builds one compact state summary in priority order: Disabled wins,
    /// then active TabItem selection, then TogglePattern On/Off, then
    /// ExpandCollapsePattern Expanded/Collapsed, then a short Value preview for
    /// Edit/ComboBox controls.
    /// </summary>
    public static string? BuildStateSummary(
        bool isEnabled,
        string? controlType,
        string? toggleState = null,
        string? expandCollapseState = null,
        string? value = null,
        bool isSelected = false)
    {
        if (!isEnabled)
        {
            return "Disabled";
        }

        if (isSelected &&
            !string.IsNullOrWhiteSpace(controlType) &&
            controlType.Contains("TabItem", StringComparison.OrdinalIgnoreCase))
        {
            return "Selected";
        }

        if (!string.IsNullOrWhiteSpace(toggleState))
        {
            if (string.Equals(toggleState.Trim(), "On", StringComparison.OrdinalIgnoreCase))
            {
                return "On";
            }

            if (string.Equals(toggleState.Trim(), "Off", StringComparison.OrdinalIgnoreCase))
            {
                return "Off";
            }
        }

        if (!string.IsNullOrWhiteSpace(expandCollapseState))
        {
            if (string.Equals(expandCollapseState.Trim(), "Expanded", StringComparison.OrdinalIgnoreCase))
            {
                return "Expanded";
            }

            if (string.Equals(expandCollapseState.Trim(), "Collapsed", StringComparison.OrdinalIgnoreCase))
            {
                return "Collapsed";
            }
        }

        if (IsValueControl(controlType))
        {
            var compact = CollapseWhitespace(value);
            if (compact.Length > 0)
            {
                var previewBudget = Math.Max(0, MaxStateSummaryLength - ValuePrefix.Length);
                var preview = compact.Length <= previewBudget
                    ? compact
                    : compact[..previewBudget].TrimEnd();
                if (preview.Length > 0)
                {
                    return ValuePrefix + preview;
                }
            }
        }

        return null;
    }

    private static bool IsValueControl(string? controlType)
    {
        if (string.IsNullOrWhiteSpace(controlType))
        {
            return false;
        }

        var normalized = controlType.Trim();
        return normalized.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("ComboBox", StringComparison.OrdinalIgnoreCase);
    }

    private static string CollapseWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? string.Empty : string.Join(' ', parts);
    }
}

/// <summary>
/// Runs a measurement-only UIA pass for one window. It never guesses semantic
/// roles and never builds a "pressable set": ControlType stays the raw UIA
/// value supplied by the source.
/// </summary>
public sealed class UiaGrounder : IUiElementFinder
{
    public const int DeepSearchMaxElements = 2000;
    public const int DeepSearchMaxElapsedMs = 1000;
    public const int DefaultFindMaxResults = 15;
    private const int MaxFindQueries = 6;
    private const int MaxOcrCacheEntries = 4;

    private static readonly string[] InteractiveControlHints =
    [
        "Button",
        "Edit",
        "Link",
        "MenuItem",
        "TabItem",
        "ListItem",
        "ComboBox",
        "CheckBox"
    ];

    private readonly IUiaSource _source;
    private readonly ScreenMapper? _screenMapper;
    private readonly Dictionary<string, IReadOnlyList<UIElement>> _ocrCache =
        new(StringComparer.Ordinal);
    private readonly object _ocrCacheLock = new();

    public UiaGrounder(IUiaSource source, IOcrProcessor? ocrProcessor = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _screenMapper = ocrProcessor is null ? null : new ScreenMapper(ocrProcessor);
    }

    public IReadOnlyList<UiElementMatch> FindElements(
        IntPtr targetHwnd,
        string query,
        IReadOnlyList<UIElement>? fallbackOcrOrExisting,
        CapturedFrame frame,
        int maxResults = DefaultFindMaxResults)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0)
        {
            return Array.Empty<UiElementMatch>();
        }

        var tokens = query
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return Array.Empty<UiElementMatch>();
        }

        IReadOnlyList<UIElement> uiaElements = Array.Empty<UIElement>();
        if (targetHwnd != IntPtr.Zero)
        {
            uiaElements = _source is Win32UiaSource win32
                ? DisambiguateDuplicateIds(
                    win32.Walk(targetHwnd, DeepSearchMaxElements, DeepSearchMaxElapsedMs))
                : Ground(targetHwnd);
        }

        return MatchElements(uiaElements, fallbackOcrOrExisting, tokens, frame, maxResults);
    }

    public async Task<IReadOnlyList<UiElementMatch>> FindElementsAsync(
        IntPtr targetHwnd,
        IReadOnlyList<string> queries,
        IReadOnlyList<UIElement>? fallbackOcrOrExisting,
        CapturedFrame frame,
        int maxResults = DefaultFindMaxResults)
    {
        var keywords = NormalizeQueries(queries);
        if (keywords.Length == 0 || maxResults <= 0)
        {
            return Array.Empty<UiElementMatch>();
        }

        // Source A: one COM-safe deep UIA walk on the pinned target HWND.
        var uiaTask = Task.Run(() =>
        {
            if (targetHwnd == IntPtr.Zero)
            {
                return (IReadOnlyList<UIElement>)Array.Empty<UIElement>();
            }

            return _source is Win32UiaSource win32
                ? DisambiguateDuplicateIds(
                    win32.Walk(
                        targetHwnd,
                        DeepSearchMaxElements,
                        DeepSearchMaxElapsedMs))
                : Ground(targetHwnd);
        });

        // Source B: Windows OCR against the already-captured PNG bytes, in
        // parallel with the UIA walk. Frames are cached by SHA-256 so repeat
        // find_ui calls on the same screenshot do not re-run OCR.
        var ocrTask = GetOcrElementsAsync(fallbackOcrOrExisting, frame);

        await Task.WhenAll(uiaTask, ocrTask).ConfigureAwait(false);

        var uiaElements = await uiaTask.ConfigureAwait(false);
        var ocrElements = await ocrTask.ConfigureAwait(false);
        return SearchElements(uiaElements, ocrElements, keywords, frame, maxResults);
    }

    private async Task<IReadOnlyList<UIElement>> GetOcrElementsAsync(
        IReadOnlyList<UIElement>? fallbackOcrOrExisting,
        CapturedFrame frame)
    {
        var fallback = (fallbackOcrOrExisting ?? Array.Empty<UIElement>())
            .Where(element => element is not null &&
                string.Equals(
                    element.GetSource(),
                    "ocr",
                    StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (_screenMapper is null ||
            frame is null ||
            frame.PngBytes is not { Length: > 0 } bytes)
        {
            return fallback;
        }

        var cacheKey = Convert.ToHexString(SHA256.HashData(bytes));
        lock (_ocrCacheLock)
        {
            if (_ocrCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }
        }

        IReadOnlyList<UIElement> mapped;
        try
        {
            var items = await _screenMapper.MapAsync(bytes).ConfigureAwait(false);
            mapped = items.Where(element => element is not null).ToArray();
        }
        catch
        {
            mapped = Array.Empty<UIElement>();
        }

        if (mapped.Count == 0)
        {
            return fallback;
        }

        lock (_ocrCacheLock)
        {
            if (_ocrCache.Count >= MaxOcrCacheEntries && !_ocrCache.ContainsKey(cacheKey))
            {
                var oldest = _ocrCache.Keys.FirstOrDefault();
                if (oldest is not null)
                {
                    _ocrCache.Remove(oldest);
                }
            }

            _ocrCache[cacheKey] = mapped;
        }

        return mapped;
    }

    private static string[] NormalizeQueries(IReadOnlyList<string>? queries)
    {
        if (queries is null || queries.Count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        foreach (var raw in queries)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var compact = string.Join(
                ' ',
                raw.Split(
                    (char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (compact.Length == 0)
            {
                continue;
            }

            if (!result.Contains(compact, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(compact);
            }

            if (result.Count >= MaxFindQueries)
            {
                break;
            }
        }

        return result.ToArray();
    }

    private static IReadOnlyList<UiElementMatch> SearchElements(
        IReadOnlyList<UIElement> uiaElements,
        IReadOnlyList<UIElement> ocrElements,
        string[] queries,
        CapturedFrame frame,
        int maxResults)
    {
        var combined = uiaElements.Concat(ocrElements).Where(element => element is not null).ToArray();
        var hasSidebarCluster = UiRegionClassifier.HasSidebarCluster(combined, frame);

        var raw = new List<RawMatch>();
        foreach (var element in uiaElements)
        {
            AddRawMatch(raw, element, "uia", queries, frame, hasSidebarCluster);
        }

        foreach (var element in ocrElements)
        {
            AddRawMatch(raw, element, "ocr", queries, frame, hasSidebarCluster);
        }

        var uiaMatches = raw.Where(match => match.Source == "uia").ToList();
        var ocrMatches = raw.Where(match => match.Source == "ocr").ToList();
        var consumedOcr = new HashSet<int>();
        var merged = new List<RawMatch>();

        foreach (var uiaMatch in uiaMatches)
        {
            var bestIndex = -1;
            var bestScore = double.MinValue;
            for (var index = 0; index < ocrMatches.Count; index++)
            {
                if (consumedOcr.Contains(index))
                {
                    continue;
                }

                var ocrMatch = ocrMatches[index];
                if (!TryMergeOverlap(uiaMatch, ocrMatch, frame))
                {
                    continue;
                }

                if (ocrMatch.Score > bestScore)
                {
                    bestScore = ocrMatch.Score;
                    bestIndex = index;
                }
            }

            if (bestIndex >= 0)
            {
                consumedOcr.Add(bestIndex);
                merged.Add(MergeMatches(uiaMatch, ocrMatches[bestIndex]));
            }
            else
            {
                merged.Add(uiaMatch);
            }
        }

        for (var index = 0; index < ocrMatches.Count; index++)
        {
            if (!consumedOcr.Contains(index))
            {
                merged.Add(ocrMatches[index]);
            }
        }

        return merged
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Y)
            .ThenBy(match => match.X)
            .ThenBy(match => match.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .Select(match => new UiElementMatch(
                match.Element,
                match.Id,
                match.Name,
                match.HelpText,
                match.ControlType,
                match.State,
                match.X,
                match.Y,
                match.Source,
                match.Region,
                match.MatchedQueries,
                match.Width,
                match.Height))
            .ToArray();
    }

    private static void AddRawMatch(
        List<RawMatch> raw,
        UIElement? element,
        string source,
        string[] queries,
        CapturedFrame frame,
        bool hasSidebarCluster)
    {
        if (element is null)
        {
            return;
        }

        var fields = GetSearchableFields(element, source);
        if (fields.Length == 0)
        {
            return;
        }

        var matchedQueries = new List<string>();
        var bestScore = 0d;
        foreach (var query in queries)
        {
            var queryScore = ScoreQuery(fields, query);
            if (queryScore <= 0)
            {
                continue;
            }

            matchedQueries.Add(query);
            bestScore = Math.Max(bestScore, queryScore);
        }

        if (matchedQueries.Count == 0)
        {
            return;
        }

        var score = bestScore + (matchedQueries.Count - 1) * 20d;
        if (ContainsAny(element.ControlType, InteractiveControlHints))
        {
            score += 10d;
        }

        var regionKind = UiRegionClassifier.Classify(element, frame, hasSidebarCluster);
        if (regionKind == UiRegionKind.ActiveMenuOrPopup)
        {
            score += 12d;
        }

        if (!TryNormalizeLocalBox(element, source, frame, out var x, out var y, out var width, out var height))
        {
            x = 0;
            y = 0;
            width = 0;
            height = 0;
        }

        var grounded = element as GroundedElement;
        var id = element.Id?.Trim() ?? string.Empty;
        raw.Add(new RawMatch(
            element,
            source,
            id,
            (element.Name ?? string.Empty).Trim(),
            grounded?.HelpText,
            element.ControlType ?? string.Empty,
            grounded?.StateSummary,
            x,
            y,
            width,
            height,
            UiRegionClassifier.ToWireName(regionKind),
            matchedQueries,
            score));
    }

    private static string[] GetSearchableFields(UIElement element, string source)
    {
        var fields = new List<string>();
        AddField(fields, element.Name);
        if (string.Equals(source, "uia", StringComparison.OrdinalIgnoreCase))
        {
            AddField(fields, element.Id);
            AddField(fields, element.ControlType);
            if (element is GroundedElement grounded)
            {
                AddField(fields, grounded.HelpText);
                AddField(fields, grounded.AcceleratorKey);
                AddField(fields, grounded.StateSummary);
                AddField(fields, grounded.FullDescription);
                AddField(fields, grounded.LabeledBy);
            }
        }

        return fields.ToArray();
    }

    private static void AddField(List<string> fields, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            fields.Add(value.Trim());
        }
    }

    private static double ScoreQuery(IReadOnlyList<string> fields, string query)
    {
        var best = 0d;
        foreach (var field in fields)
        {
            if (field.Length == 0)
            {
                continue;
            }

            if (ContainsWholePhrase(field, query))
            {
                best = Math.Max(best, 100d);
            }

            if (ContainsTokenPrefix(field, query))
            {
                best = Math.Max(best, 70d);
            }

            if (field.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                best = Math.Max(best, 45d);
            }
        }

        var tokens = SplitTokens(query);
        if (tokens.Length > 1 &&
            tokens.All(token => fields.Any(field =>
                field.Contains(token, StringComparison.OrdinalIgnoreCase))))
        {
            best = Math.Max(best, 30d);
        }

        return best;
    }

    private static bool ContainsWholePhrase(string field, string query)
    {
        var searchFrom = 0;
        while (searchFrom <= field.Length - query.Length)
        {
            var index = field.IndexOf(query, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return false;
            }

            var beforeOk = index == 0 || !char.IsLetterOrDigit(field[index - 1]);
            var afterIndex = index + query.Length;
            var afterOk = afterIndex >= field.Length || !char.IsLetterOrDigit(field[afterIndex]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            searchFrom = index + 1;
        }

        return false;
    }

    private static bool ContainsTokenPrefix(string field, string query)
    {
        var fieldTokens = SplitTokens(field);
        var queryTokens = SplitTokens(query);
        if (fieldTokens.Length == 0 || queryTokens.Length == 0)
        {
            return false;
        }

        return queryTokens.All(queryToken =>
            fieldTokens.Any(fieldToken =>
                fieldToken.StartsWith(queryToken, StringComparison.OrdinalIgnoreCase)));
    }

    private static string[] SplitTokens(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<string>();
        }

        var tokens = new List<string>();
        var start = -1;
        for (var index = 0; index <= value.Length; index++)
        {
            var isWord = index < value.Length && char.IsLetterOrDigit(value[index]);
            if (isWord)
            {
                if (start < 0)
                {
                    start = index;
                }

                continue;
            }

            if (start >= 0)
            {
                tokens.Add(value.Substring(start, index - start));
                start = -1;
            }
        }

        return tokens.ToArray();
    }

    private static bool TryNormalizeLocalBox(
        UIElement element,
        string source,
        CapturedFrame frame,
        out double x,
        out double y,
        out double width,
        out double height)
    {
        x = 0;
        y = 0;
        width = 0;
        height = 0;
        if (!TryGetLocalPixelBox(element, source, frame, out var localX, out var localY, out var localWidth, out var localHeight) ||
            frame is null ||
            frame.Width <= 0 ||
            frame.Height <= 0)
        {
            return false;
        }

        x = ClampFiniteUnit((localX + (localWidth / 2d)) / frame.Width);
        y = ClampFiniteUnit((localY + (localHeight / 2d)) / frame.Height);
        width = ClampFiniteUnit(localWidth / frame.Width);
        height = ClampFiniteUnit(localHeight / frame.Height);
        return true;
    }

    private static bool TryGetLocalPixelBox(
        UIElement element,
        string source,
        CapturedFrame? frame,
        out double x,
        out double y,
        out double width,
        out double height)
    {
        x = 0;
        y = 0;
        width = 0;
        height = 0;
        if (element?.BoundingBox is not { } box)
        {
            return false;
        }

        if (!double.IsFinite(box.X) ||
            !double.IsFinite(box.Y) ||
            !double.IsFinite(box.Width) ||
            !double.IsFinite(box.Height))
        {
            return false;
        }

        var isOcr = string.Equals(source, "ocr", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(element.GetSource(), "ocr", StringComparison.OrdinalIgnoreCase);
        var originX = isOcr || frame is null ? 0d : frame.X;
        var originY = isOcr || frame is null ? 0d : frame.Y;
        x = box.X - originX;
        y = box.Y - originY;
        width = Math.Max(0d, box.Width);
        height = Math.Max(0d, box.Height);
        return double.IsFinite(x) &&
               double.IsFinite(y) &&
               double.IsFinite(width) &&
               double.IsFinite(height);
    }

    private static bool TryMergeOverlap(RawMatch uia, RawMatch ocr, CapturedFrame frame)
    {
        if (!TryGetLocalPixelBox(uia.Element, "uia", frame, out var ux, out var uy, out var uw, out var uh) ||
            !TryGetLocalPixelBox(ocr.Element, "ocr", frame, out var ox, out var oy, out var ow, out var oh))
        {
            return false;
        }

        var ocrCenterX = ox + (ow / 2d);
        var ocrCenterY = oy + (oh / 2d);
        var centerInside =
            ocrCenterX >= ux &&
            ocrCenterX <= ux + uw &&
            ocrCenterY >= uy &&
            ocrCenterY <= uy + uh;

        var left = Math.Max(ux, ox);
        var top = Math.Max(uy, oy);
        var right = Math.Min(ux + uw, ox + ow);
        var bottom = Math.Min(uy + uh, oy + oh);
        var intersection = Math.Max(0d, right - left) * Math.Max(0d, bottom - top);
        var union = (uw * uh) + (ow * oh) - intersection;
        var iou = union > 0d ? intersection / union : 0d;

        if (!centerInside && iou < 0.4d)
        {
            return false;
        }

        return TextsAreSimilar(uia, ocr);
    }

    private static bool TextsAreSimilar(RawMatch uia, RawMatch ocr)
    {
        var uiaText = string.Join(
            ' ',
            new[]
            {
                uia.Name,
                uia.HelpText ?? string.Empty,
                (uia.Element as GroundedElement)?.FullDescription ?? string.Empty,
                (uia.Element as GroundedElement)?.LabeledBy ?? string.Empty
            });
        var ocrText = ocr.Name;
        var normalizedUia = NormalizeAlphanumeric(uiaText);
        var normalizedOcr = NormalizeAlphanumeric(ocrText);
        if (normalizedUia.Length == 0 || normalizedOcr.Length == 0)
        {
            return false;
        }

        if (normalizedUia.Contains(normalizedOcr, StringComparison.Ordinal) ||
            normalizedOcr.Contains(normalizedUia, StringComparison.Ordinal))
        {
            return true;
        }

        var uiaTokens = SplitTokens(normalizedUia)
            .Where(token => token.Length >= 3)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return SplitTokens(normalizedOcr)
            .Where(token => token.Length >= 3)
            .Any(uiaTokens.Contains);
    }

    private static string NormalizeAlphanumeric(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
        }

        return builder.ToString();
    }

    private static RawMatch MergeMatches(RawMatch uia, RawMatch ocr)
    {
        var matchedQueries = uia.MatchedQueries
            .Concat(ocr.MatchedQueries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var score = Math.Max(uia.Score, ocr.Score) +
                    (Math.Min(uia.Score, ocr.Score) * 0.5d) +
                    25d;
        var useOcrBox = uia.Width <= 0d || uia.Height <= 0d;
        return new RawMatch(
            uia.Element,
            "uia+ocr",
            uia.Id,
            uia.Name.Length > 0 ? uia.Name : ocr.Name,
            uia.HelpText,
            uia.ControlType,
            uia.State,
            useOcrBox ? ocr.X : uia.X,
            useOcrBox ? ocr.Y : uia.Y,
            useOcrBox ? ocr.Width : uia.Width,
            useOcrBox ? ocr.Height : uia.Height,
            uia.Region,
            matchedQueries,
            score);
    }

    private static bool ContainsAny(string? value, string[] hints)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var hint in hints)
        {
            if (value.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record RawMatch(
        UIElement Element,
        string Source,
        string Id,
        string Name,
        string? HelpText,
        string ControlType,
        string? State,
        double X,
        double Y,
        double Width,
        double Height,
        string Region,
        IReadOnlyList<string> MatchedQueries,
        double Score);

    internal static IReadOnlyList<UiElementMatch> MatchElements(
        IReadOnlyList<UIElement>? uiaElements,
        IReadOnlyList<UIElement>? fallbackOcrOrExisting,
        string[] tokens,
        CapturedFrame frame,
        int maxResults)
    {
        var matches = new List<UiElementMatch>(Math.Min(maxResults, 16));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(IReadOnlyList<UIElement>? source)
        {
            if (source is null || matches.Count >= maxResults)
            {
                return;
            }

            foreach (var element in source)
            {
                if (matches.Count >= maxResults)
                {
                    break;
                }

                if (element is null || !MatchesAllTokens(element, tokens))
                {
                    continue;
                }

                var key = $"{element.Id}|{element.Name}|{Math.Round(element.BoundingBox.X)}|{Math.Round(element.BoundingBox.Y)}";
                if (!seen.Add(key))
                {
                    continue;
                }

                var grounded = element as GroundedElement;
                var (nx, ny) = NormalizeCenter(element.BoundingBox, frame);
                matches.Add(new UiElementMatch(
                    element,
                    element.Id ?? string.Empty,
                    element.Name ?? string.Empty,
                    grounded?.HelpText,
                    element.ControlType ?? string.Empty,
                    grounded?.StateSummary,
                    nx,
                    ny));
            }
        }

        Collect(uiaElements);
        if (matches.Count < maxResults)
        {
            Collect(fallbackOcrOrExisting);
        }

        return matches;
    }

    private static bool MatchesAllTokens(UIElement element, string[] tokens)
    {
        var grounded = element as GroundedElement;
        var name = element.Name ?? string.Empty;
        var help = grounded?.HelpText ?? string.Empty;
        var controlType = element.ControlType ?? string.Empty;

        foreach (var token in tokens)
        {
            if (!name.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                !help.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                !controlType.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static (double X, double Y) NormalizeCenter(BoundingBox box, CapturedFrame frame)
    {
        if (box is null || frame is null || frame.Width <= 0 || frame.Height <= 0)
        {
            return (0d, 0d);
        }

        var centerX = box.X + (box.Width / 2.0);
        var centerY = box.Y + (box.Height / 2.0);

        // UIA bounds are screen pixels; translate relative to frame origin when
        // frame has non-zero origin and the point lies in/near screen space.
        var localX = centerX - frame.X;
        var localY = centerY - frame.Y;

        var normX = localX / frame.Width;
        var normY = localY / frame.Height;

        return (
            ClampFiniteUnit(normX),
            ClampFiniteUnit(normY));
    }

    private static double ClampFiniteUnit(double value)
    {
        if (!double.IsFinite(value))
        {
            return 0d;
        }

        return Math.Round(Math.Clamp(value, 0d, 1d), 4);
    }

    public IReadOnlyList<UIElement> Ground(IntPtr hwnd)
    {
        var measured = _source.Ground(hwnd);
        if (measured is null || measured.Count == 0)
        {
            return Array.Empty<UIElement>();
        }

        var result = new List<UIElement>(measured.Count);
        foreach (var element in measured)
        {
            if (element is null)
            {
                continue;
            }

            if (element is GroundedElement grounded)
            {
                result.Add(grounded);
                continue;
            }

            // Preserve measurements from sources that return plain UIElement.
            result.Add(new GroundedElement
            {
                Id = element.Id,
                Name = element.Name,
                ControlType = element.ControlType,
                BoundingBox = element.BoundingBox,
                Confidence = 1d,
                Source = "uia"
            });
        }

        return DisambiguateDuplicateIds(result);
    }

    /// <summary>
    /// Keeps unique AutomationIds verbatim and turns duplicate non-empty IDs
    /// (for example Edge tab "view_24") into deterministic "id#1", "id#2", ...
    /// so a later click_element target selects one exact control.
    /// </summary>
    private static IReadOnlyList<UIElement> DisambiguateDuplicateIds(
        IReadOnlyList<UIElement> elements)
    {
        if (elements.Count == 0)
        {
            return elements;
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in elements)
        {
            var id = element?.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            counts[id] = counts.TryGetValue(id, out var count) ? count + 1 : 1;
        }

        var hasDuplicates = false;
        foreach (var count in counts.Values)
        {
            if (count > 1)
            {
                hasDuplicates = true;
                break;
            }
        }

        if (!hasDuplicates)
        {
            return elements;
        }

        var occurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<UIElement>(elements.Count);
        foreach (var element in elements)
        {
            if (element is null)
            {
                continue;
            }

            var id = element.Id;
            if (string.IsNullOrWhiteSpace(id) ||
                !counts.TryGetValue(id, out var count) ||
                count <= 1)
            {
                result.Add(element);
                continue;
            }

            var occurrence = occurrences.TryGetValue(id, out var seen) ? seen + 1 : 1;
            occurrences[id] = occurrence;
            var suffix = $"#{occurrence}";
            var baseId = id;
            var maxBaseLength = MaxElementIdLength - suffix.Length;
            if (baseId.Length > maxBaseLength)
            {
                baseId = baseId[..maxBaseLength];
            }

            var uniqueId = baseId + suffix;
            result.Add(element is GroundedElement grounded
                ? grounded with { Id = uniqueId }
                : element);
        }

        return result;
    }

    private const int MaxElementIdLength = 128;

    internal static GroundedElement ToGroundedElement(UiaNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return new GroundedElement
        {
            Id = node.Id,
            Name = node.Name,
            ControlType = node.ControlType,
            BoundingBox = node.BoundingBox,
            Confidence = 1d,
            Source = "uia",
            HelpText = UiaSemantics.NormalizeHelpText(node.HelpText),
            StateSummary = node.StateSummary,
            AcceleratorKey = UiaSemantics.NormalizeAcceleratorKey(node.AcceleratorKey),
            FullDescription = UiaSemantics.NormalizeHelpText(node.FullDescription),
            LabeledBy = UiaSemantics.NormalizeHelpText(node.LabeledBy)
        };
    }
}

/// <summary>
/// Internal seam over the real UIA tree so traversal budgeting and offscreen
/// subtree pruning can be unit-tested offline with a fake tree.
/// </summary>
internal interface IUiaElementAdapter
{
    object? GetRoot(IntPtr hwnd);

    bool TryReadNode(object element, int index, out UiaNode? node, out bool skipSubtree);

    IEnumerable<object?> GetChildren(object element);
}

/// <summary>
/// Real UIA tree walk via Windows UI Automation. Purely measurement-only:
/// name, raw ControlType programmatic name, AutomationId, bounding rect and
/// optional compact HelpText/state semantics. Traversal is budgeted and skips
/// offscreen subtrees so a huge browser/DOM tree cannot stall grounding.
/// </summary>
public sealed class Win32UiaSource : IUiaSource
{
    public const int DefaultMaxElements = 600;
    public const int DefaultMaxElapsedMs = 400;

    private readonly IUiaElementAdapter _adapter;
    private readonly int _maxElements;
    private readonly int _maxElapsedMs;
    private readonly Func<long> _elapsedMilliseconds;

    public Win32UiaSource(
        int maxElements = DefaultMaxElements,
        int maxElapsedMs = DefaultMaxElapsedMs,
        Func<long>? elapsedMilliseconds = null)
        : this(new Win32UiaElementAdapter(), maxElements, maxElapsedMs, elapsedMilliseconds)
    {
    }

    internal Win32UiaSource(
        IUiaElementAdapter adapter,
        int maxElements = DefaultMaxElements,
        int maxElapsedMs = DefaultMaxElapsedMs,
        Func<long>? elapsedMilliseconds = null)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _maxElements = maxElements > 0 ? maxElements : DefaultMaxElements;
        _maxElapsedMs = maxElapsedMs > 0 ? maxElapsedMs : DefaultMaxElapsedMs;
        _elapsedMilliseconds = elapsedMilliseconds ?? DefaultElapsedMilliseconds;
    }

    public IReadOnlyList<UIElement> Ground(IntPtr hwnd)
    {
        return Walk(hwnd, _maxElements, _maxElapsedMs);
    }

    /// <summary>
    /// Traverses the UIA tree with explicit element/time caps. Normal grounding
    /// uses 600 / 400ms; the on-demand <c>find_ui</c> tool calls this with
    /// 2000 / 1000ms.
    /// </summary>
    internal IReadOnlyList<UIElement> Walk(IntPtr hwnd, int maxElements, int maxElapsedMs)
    {
        if (hwnd == IntPtr.Zero)
        {
            return Array.Empty<UIElement>();
        }

        var effectiveMaxElements = maxElements > 0 ? maxElements : DefaultMaxElements;
        var effectiveMaxElapsedMs = maxElapsedMs > 0 ? maxElapsedMs : DefaultMaxElapsedMs;

        var elements = new List<UIElement>();
        try
        {
            var root = _adapter.GetRoot(hwnd);
            if (root is null)
            {
                return elements;
            }

            var pending = new Stack<object>();
            pending.Push(root);
            var startedAt = _elapsedMilliseconds();

            while (pending.Count > 0)
            {
                if (elements.Count >= effectiveMaxElements ||
                    _elapsedMilliseconds() - startedAt >= effectiveMaxElapsedMs)
                {
                    break;
                }

                var current = pending.Pop();
                var skipSubtree = false;
                try
                {
                    if (_adapter.TryReadNode(current, elements.Count, out var node, out skipSubtree) &&
                        node is not null)
                    {
                        elements.Add(UiaGrounder.ToGroundedElement(node));
                    }
                }
                catch
                {
                    // Element disappeared or is not readable; skip it.
                }

                if (skipSubtree ||
                    elements.Count >= effectiveMaxElements ||
                    _elapsedMilliseconds() - startedAt >= effectiveMaxElapsedMs)
                {
                    continue;
                }

                try
                {
                    foreach (var child in _adapter.GetChildren(current))
                    {
                        if (child is not null)
                        {
                            pending.Push(child);
                        }
                    }
                }
                catch
                {
                    // Child enumeration failed; continue with remaining elements.
                }
            }
        }
        catch
        {
            // UIA unavailable for this window (e.g. elevated/protected process):
            // return whatever was measured so OCR can still contribute.
        }

        return elements;
    }

    private static long DefaultElapsedMilliseconds()
    {
        return (long)(System.Diagnostics.Stopwatch.GetTimestamp()
                      * 1000.0
                      / System.Diagnostics.Stopwatch.Frequency);
    }

    private sealed class Win32UiaElementAdapter : IUiaElementAdapter
    {
        public object? GetRoot(IntPtr hwnd)
        {
            return System.Windows.Automation.AutomationElement.FromHandle(hwnd);
        }

        public bool TryReadNode(
            object element,
            int index,
            out UiaNode? node,
            out bool skipSubtree)
        {
            node = null;
            skipSubtree = false;
            if (element is not System.Windows.Automation.AutomationElement current)
            {
                return false;
            }

            var info = current.Current;
            if (TryReadBool(() => info.IsOffscreen, fallback: false))
            {
                skipSubtree = true;
                return false;
            }

            var bounds = info.BoundingRectangle;
            var automationId = info.AutomationId ?? string.Empty;
            var controlType = info.ControlType?.ProgrammaticName ?? string.Empty;
            var name = info.Name ?? string.Empty;

            var helpText = TryRead(() => UiaSemantics.NormalizeHelpText(info.HelpText));
            var acceleratorKey = TryRead(() => UiaSemantics.NormalizeAcceleratorKey(info.AcceleratorKey));
            var fullDescription = TryRead(() =>
            {
                var property = System.Windows.Automation.AutomationProperty.LookupById(30159);
                return property is null
                    ? null
                    : UiaSemantics.NormalizeHelpText(
                        current.GetCurrentPropertyValue(property) as string);
            });
            var labeledBy = TryRead(() =>
            {
                var labeled = current.GetCurrentPropertyValue(
                    System.Windows.Automation.AutomationElement.LabeledByProperty);
                return UiaSemantics.NormalizeHelpText(
                    (labeled as System.Windows.Automation.AutomationElement)?
                        .Current.Name);
            });
            var isEnabled = TryReadBool(() => info.IsEnabled, fallback: true);
            var toggleState = TryRead(() => ReadToggleState(current));
            var expandState = TryRead(() => ReadExpandCollapseState(current));
            var value = ReadValue(current, controlType);
            var isSelectedTab =
                controlType.Contains("TabItem", StringComparison.OrdinalIgnoreCase) &&
                TryReadBool(() => ReadIsSelected(current), fallback: false);
            var stateSummary = UiaSemantics.BuildStateSummary(
                isEnabled,
                controlType,
                toggleState,
                expandState,
                value,
                isSelectedTab);

            node = new UiaNode
            {
                Id = string.IsNullOrWhiteSpace(automationId)
                    ? $"uia-{index}"
                    : automationId,
                Name = name,
                ControlType = controlType,
                BoundingBox = new BoundingBox
                {
                    X = bounds.X,
                    Y = bounds.Y,
                    Width = bounds.Width,
                    Height = bounds.Height
                },
                HelpText = helpText,
                StateSummary = stateSummary,
                AcceleratorKey = acceleratorKey,
                FullDescription = fullDescription,
                LabeledBy = labeledBy
            };
            return true;
        }

        public IEnumerable<object?> GetChildren(object element)
        {
            var children = new List<object?>();
            if (element is not System.Windows.Automation.AutomationElement current)
            {
                return children;
            }

            try
            {
                var walker = System.Windows.Automation.TreeWalker.RawViewWalker;
                var child = walker.GetFirstChild(current);
                while (child is not null)
                {
                    children.Add(child);
                    child = walker.GetNextSibling(child);
                }
            }
            catch
            {
                // Child enumeration failed; parent loop continues elsewhere.
            }

            return children;
        }

        private static string? ReadToggleState(System.Windows.Automation.AutomationElement element)
        {
            try
            {
                if (element.TryGetCurrentPattern(
                        System.Windows.Automation.TogglePattern.Pattern,
                        out var pattern) &&
                    pattern is System.Windows.Automation.TogglePattern toggle)
                {
                    return toggle.Current.ToggleState switch
                    {
                        System.Windows.Automation.ToggleState.On => "On",
                        System.Windows.Automation.ToggleState.Off => "Off",
                        _ => null
                    };
                }
            }
            catch
            {
                // Pattern or property unavailable for this control.
            }

            return null;
        }

        private static string? ReadExpandCollapseState(System.Windows.Automation.AutomationElement element)
        {
            try
            {
                if (element.TryGetCurrentPattern(
                        System.Windows.Automation.ExpandCollapsePattern.Pattern,
                        out var pattern) &&
                    pattern is System.Windows.Automation.ExpandCollapsePattern expand)
                {
                    return expand.Current.ExpandCollapseState switch
                    {
                        System.Windows.Automation.ExpandCollapseState.Expanded => "Expanded",
                        System.Windows.Automation.ExpandCollapseState.Collapsed => "Collapsed",
                        _ => null
                    };
                }
            }
            catch
            {
                // Pattern or property unavailable for this control.
            }

            return null;
        }

        private static bool ReadIsSelected(System.Windows.Automation.AutomationElement element)
        {
            try
            {
                if (element.TryGetCurrentPattern(
                        System.Windows.Automation.SelectionItemPattern.Pattern,
                        out var pattern) &&
                    pattern is System.Windows.Automation.SelectionItemPattern selection)
                {
                    return selection.Current.IsSelected;
                }
            }
            catch
            {
                // SelectionItemPattern unavailable for this control.
            }

            return false;
        }

        private static string? ReadValue(
            System.Windows.Automation.AutomationElement element,
            string controlType)
        {
            if (string.IsNullOrWhiteSpace(controlType) ||
                (!controlType.Contains("Edit", StringComparison.OrdinalIgnoreCase) &&
                 !controlType.Contains("ComboBox", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            try
            {
                if (element.TryGetCurrentPattern(
                        System.Windows.Automation.ValuePattern.Pattern,
                        out var pattern) &&
                    pattern is System.Windows.Automation.ValuePattern valuePattern)
                {
                    return valuePattern.Current.Value ?? string.Empty;
                }
            }
            catch
            {
                // ValuePattern unavailable for this control.
            }

            return null;
        }

        private static T? TryRead<T>(Func<T?> reader)
        {
            try
            {
                return reader();
            }
            catch
            {
                return default;
            }
        }

        private static bool TryReadBool(Func<bool> reader, bool fallback)
        {
            try
            {
                return reader();
            }
            catch
            {
                return fallback;
            }
        }
    }
}
