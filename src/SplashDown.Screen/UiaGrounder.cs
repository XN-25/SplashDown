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
}

/// <summary>
/// Safe normalization helpers for optional UIA semantics captured by the
/// measurement pass. Pure and offline-testable.
/// </summary>
public static class UiaSemantics
{
    public const int MaxHelpTextLength = 45;
    public const int MaxStateSummaryLength = 25;
    private const string ValuePrefix = "Value: ";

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
    /// then TogglePattern On/Off, then ExpandCollapsePattern Expanded/Collapsed,
    /// then a short Value preview for Edit/ComboBox controls.
    /// </summary>
    public static string? BuildStateSummary(
        bool isEnabled,
        string? controlType,
        string? toggleState = null,
        string? expandCollapseState = null,
        string? value = null)
    {
        if (!isEnabled)
        {
            return "Disabled";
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
public sealed class UiaGrounder
{
    private readonly IUiaSource _source;

    public UiaGrounder(IUiaSource source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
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

        return result;
    }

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
            StateSummary = node.StateSummary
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
        if (hwnd == IntPtr.Zero)
        {
            return Array.Empty<UIElement>();
        }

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
                if (elements.Count >= _maxElements ||
                    _elapsedMilliseconds() - startedAt >= _maxElapsedMs)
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
                    elements.Count >= _maxElements ||
                    _elapsedMilliseconds() - startedAt >= _maxElapsedMs)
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
            var isEnabled = TryReadBool(() => info.IsEnabled, fallback: true);
            var toggleState = TryRead(() => ReadToggleState(current));
            var expandState = TryRead(() => ReadExpandCollapseState(current));
            var value = ReadValue(current, controlType);
            var stateSummary = UiaSemantics.BuildStateSummary(
                isEnabled,
                controlType,
                toggleState,
                expandState,
                value);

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
                StateSummary = stateSummary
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
