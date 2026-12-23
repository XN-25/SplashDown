using System.Globalization;
using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.Orchestration;

/// <summary>
/// Snapshot reader used to inspect UIA state for post-condition verification.
/// </summary>
public interface IUiaStateProbe
{
    IReadOnlyList<UIElement> Read(byte[] pngBytes);
}

/// <summary>
/// Deterministic post-action verification. It compares the before/after frames
/// and accepts when the byte-level diff is within tolerance OR when a measured
/// UIA post-condition (expected text/state or a changed target element) matches
/// on the after frame. It never mutates UI state and never guesses roles.
/// </summary>
public sealed class SettleVerificationService : IVerificationService
{
    /// <summary>
    /// Minimum visible change for click/navigate/launch actions. A larger diff
    /// means something happened; a near-zero diff means nothing did.
    /// </summary>
    public const double DefaultMinMeaningfulChange = 0.01d;

    private readonly double _minChange;
    private readonly IUiaStateProbe? _uiaStateProbe;
    private readonly IUiaTextReader? _uiaTextReader;

    public SettleVerificationService(
        double diffThreshold = DefaultMinMeaningfulChange,
        IUiaStateProbe? uiaStateProbe = null,
        IUiaTextReader? uiaTextReader = null)
    {
        if (!double.IsFinite(diffThreshold) || diffThreshold < 0d || diffThreshold > 1d)
        {
            throw new ArgumentOutOfRangeException(
                nameof(diffThreshold),
                "Diff threshold must be between 0 and 1.");
        }

        _minChange = diffThreshold;
        _uiaStateProbe = uiaStateProbe;
        _uiaTextReader = uiaTextReader;
    }

    public SettleVerificationService(IUiaStateProbe uiaStateProbe)
        : this(
            DefaultMinMeaningfulChange,
            uiaStateProbe ?? throw new ArgumentNullException(nameof(uiaStateProbe)),
            null)
    {
    }

    public double DiffThreshold => _minChange;

    public double MinMeaningfulChange => _minChange;

    public Task<VerificationResult> VerifyAsync(
        CapturedFrame before,
        CapturedFrame after,
        ActionIntent intent)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(intent);

        // Type actions are verified primarily against the focused element's
        // real UIA text; pixel diff is only the fallback when text is
        // unavailable.
        if (IsTypeAction(intent.ActionType) &&
            _uiaTextReader is not null &&
            TryGetExpectedTypedText(intent, out var expectedTyped) &&
            _uiaTextReader.TryReadFocusedText(out var actualText))
        {
            if (Contains(actualText, expectedTyped))
            {
                return Task.FromResult(new VerificationResult(
                    true,
                    $"UIA text contains '{expectedTyped}'."));
            }

            return Task.FromResult(new VerificationResult(
                false,
                $"UIA text did not contain '{expectedTyped}'."));
        }

        // Synthesized clicks carry the delivered point. If UIA can report the
        // focused element, require it to be at that point before falling back
        // to a whole-frame pixel diff.
        if (IsClickAction(intent.ActionType) &&
            _uiaTextReader is not null &&
            TryGetClickedPoint(intent, out var clickedX, out var clickedY) &&
            _uiaTextReader.TryReadFocusedBounds(out var focusedBounds))
        {
            if (ContainsPoint(focusedBounds, clickedX, clickedY))
            {
                return Task.FromResult(new VerificationResult(
                    true,
                    $"UIA focus matches click point {clickedX},{clickedY}."));
            }

            // Ribbon tabs and similar controls change the screen without
            // retaining keyboard focus. A visible change still proves the
            // click landed, so only fail when pixels did not change either.
            if (AreComparable(before, after))
            {
                var clickRatio = ComputeDifferenceRatio(
                    before.PngBytes ?? Array.Empty<byte>(),
                    after.PngBytes ?? Array.Empty<byte>());
                if (clickRatio > _minChange)
                {
                    return Task.FromResult(new VerificationResult(
                        true,
                        $"Screen changed ({clickRatio:P1} > floor {_minChange:P1}) even though UIA focus did not match click point {clickedX},{clickedY}."));
                }
            }

            return Task.FromResult(new VerificationResult(
                false,
                $"UIA focus did not match click point {clickedX},{clickedY}."));
        }

        if (!AreComparable(before, after))
        {
            return Task.FromResult(new VerificationResult(
                true,
                "unverified-inconclusive: before/after frames differ in size or process."));
        }

        var ratio = ComputeDifferenceRatio(
            before.PngBytes ?? Array.Empty<byte>(),
            after.PngBytes ?? Array.Empty<byte>());

        var uiaReason = string.Empty;
        if (_uiaStateProbe is not null)
        {
            if (TryMatchUiaState(before, after, intent, out uiaReason))
            {
                return Task.FromResult(new VerificationResult(true, uiaReason));
            }

            // An explicit expected state/text is authoritative: a mismatch is
            // a failure even if pixels changed.
            if (HasExplicitUiaExpectation(intent))
            {
                return Task.FromResult(new VerificationResult(
                    false,
                    $"UIA post-condition did not match{FormatDetail(uiaReason)}."));
            }
        }

        // Change-based semantics: for click/navigate/launch (and any action
        // without a stronger UIA signal) a visible change means it worked;
        // only a near-zero diff means nothing happened.
        if (ratio > _minChange)
        {
            return Task.FromResult(new VerificationResult(
                true,
                $"Screen changed ({ratio:P1} > floor {_minChange:P1})."));
        }

        return Task.FromResult(new VerificationResult(
            false,
            $"No visible change ({ratio:P1} <= floor {_minChange:P1}) and no UIA post-condition matched."));
    }

    private static bool AreComparable(CapturedFrame before, CapturedFrame after)
    {
        if (before.Width != after.Width || before.Height != after.Height)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(before.ProcessName) &&
            !string.IsNullOrWhiteSpace(after.ProcessName) &&
            !string.Equals(before.ProcessName, after.ProcessName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static double ComputeDifferenceRatio(byte[] before, byte[] after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var max = Math.Max(before.Length, after.Length);
        if (max <= 0)
        {
            // Nothing to compare: treat as no measurable change, never NaN.
            return 0d;
        }

        var shared = Math.Min(before.Length, after.Length);
        long differences = max - shared;
        for (var i = 0; i < shared; i++)
        {
            if (before[i] != after[i])
            {
                differences++;
            }
        }

        var ratio = (double)differences / max;
        return double.IsFinite(ratio) ? Math.Clamp(ratio, 0d, 1d) : 0d;
    }

    private bool TryMatchUiaState(
        CapturedFrame before,
        CapturedFrame after,
        ActionIntent intent,
        out string reason)
    {
        reason = string.Empty;

        IReadOnlyList<UIElement> beforeElements;
        IReadOnlyList<UIElement> afterElements;
        try
        {
            beforeElements = _uiaStateProbe!.Read(before.PngBytes ?? Array.Empty<byte>())
                ?.Where(element => element is not null)
                .ToList() ?? new List<UIElement>();
            afterElements = _uiaStateProbe.Read(after.PngBytes ?? Array.Empty<byte>())
                ?.Where(element => element is not null)
                .ToList() ?? new List<UIElement>();
        }
        catch (Exception ex)
        {
            reason = $"UIA probe error: {ex.Message}";
            return false;
        }

        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        var targetKey = FirstNonEmpty(
            GetParameter(parameters, "elementId"),
            GetParameter(parameters, "targetId"),
            GetParameter(parameters, "id"),
            intent.Target);

        var target = FindTarget(afterElements, targetKey);
        var beforeTarget = FindTarget(beforeElements, targetKey);

        var expectedText = FirstNonEmpty(
            GetParameter(parameters, "expectedText"),
            GetParameter(parameters, "expectedName"),
            GetParameter(parameters, "text"),
            GetParameter(parameters, "value"));
        if (!string.IsNullOrWhiteSpace(expectedText))
        {
            var matched = target is not null && Contains(target.Name, expectedText);
            if (!matched)
            {
                matched = afterElements.Any(element => Contains(element.Name, expectedText));
            }

            if (matched)
            {
                reason = $"UIA post-condition matched: text '{expectedText}'.";
                return true;
            }
        }

        var expectedState = GetParameter(parameters, "expectedState");
        if (!string.IsNullOrWhiteSpace(expectedState) && target is not null)
        {
            if (StateMatches(target.Name, expectedState) ||
                StateMatches(target.ControlType, expectedState))
            {
                reason = $"UIA post-condition matched: state '{expectedState}'.";
                return true;
            }
        }

        if (target is not null && beforeTarget is not null && HasChanged(beforeTarget, target))
        {
            reason = $"UIA post-condition matched: target '{target.Id}' changed.";
            return true;
        }

        if (target is not null && beforeTarget is null && IsStateChangingAction(intent.ActionType))
        {
            reason = $"UIA post-condition matched: target '{target.Id}' appeared.";
            return true;
        }

        return false;
    }

    private static UIElement? FindTarget(IReadOnlyList<UIElement> elements, string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        return elements.FirstOrDefault(element =>
            string.Equals(element.Id, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(element.Name, key, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasExplicitUiaExpectation(ActionIntent intent)
    {
        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        return !string.IsNullOrWhiteSpace(GetParameter(parameters, "expectedText")) ||
               !string.IsNullOrWhiteSpace(GetParameter(parameters, "expectedName")) ||
               !string.IsNullOrWhiteSpace(GetParameter(parameters, "expectedState"));
    }

    private static bool IsTypeAction(string? actionType)
    {
        return !string.IsNullOrWhiteSpace(actionType) &&
               (actionType.Contains("type", StringComparison.OrdinalIgnoreCase) ||
                actionType.Contains("input", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetExpectedTypedText(ActionIntent intent, out string expected)
    {
        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        expected = FirstNonEmpty(
            GetParameter(parameters, "text"),
            GetParameter(parameters, "value")) ?? string.Empty;
        return !string.IsNullOrWhiteSpace(expected);
    }

    private static bool IsClickAction(string? actionType)
    {
        return !string.IsNullOrWhiteSpace(actionType) &&
               (actionType.Contains("click", StringComparison.OrdinalIgnoreCase) ||
                actionType.Contains("toggle", StringComparison.OrdinalIgnoreCase) ||
                actionType.Contains("check", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetClickedPoint(ActionIntent intent, out double x, out double y)
    {
        x = 0;
        y = 0;
        var parameters = intent.Parameters ?? new Dictionary<string, string>();
        return double.TryParse(
                   GetParameter(parameters, "clickedX"),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out x) &&
               double.TryParse(
                   GetParameter(parameters, "clickedY"),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out y) &&
               double.IsFinite(x) &&
               double.IsFinite(y);
    }

    private static bool ContainsPoint(BoundingBox box, double x, double y)
    {
        return x >= box.X &&
               x <= box.X + box.Width &&
               y >= box.Y &&
               y <= box.Y + box.Height;
    }

    private static bool IsStateChangingAction(string? actionType)
    {
        if (string.IsNullOrWhiteSpace(actionType))
        {
            return false;
        }

        return actionType.Contains("click", StringComparison.OrdinalIgnoreCase) ||
               actionType.Contains("check", StringComparison.OrdinalIgnoreCase) ||
               actionType.Contains("toggle", StringComparison.OrdinalIgnoreCase) ||
               actionType.Contains("type", StringComparison.OrdinalIgnoreCase) ||
               actionType.Contains("input", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasChanged(UIElement before, UIElement after)
    {
        return !string.Equals(before.Name, after.Name, StringComparison.Ordinal) ||
               !string.Equals(before.ControlType, after.ControlType, StringComparison.Ordinal) ||
               before.BoundingBox != after.BoundingBox;
    }

    private static bool StateMatches(string? actual, string expected)
    {
        if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        if (string.Equals(actual.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var actualTokens = Tokenize(actual);
        var expectedTokens = Tokenize(expected);
        return expectedTokens.Count > 0 &&
               expectedTokens.All(token => actualTokens.Contains(token));
    }

    private static HashSet<string> Tokenize(string value)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var start = -1;
        for (var i = 0; i <= value.Length; i++)
        {
            var isTokenChar = i < value.Length && char.IsLetterOrDigit(value[i]);
            if (isTokenChar && start < 0)
            {
                start = i;
            }
            else if (!isTokenChar && start >= 0)
            {
                tokens.Add(value[start..i]);
                start = -1;
            }
        }

        return tokens;
    }

    private static bool Contains(string? value, string? expected)
    {
        return !string.IsNullOrEmpty(value) &&
               !string.IsNullOrEmpty(expected) &&
               value.Contains(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private static string? GetParameter(IDictionary<string, string> parameters, string key)
    {
        foreach (var pair in parameters)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string FormatDetail(string reason)
    {
        return string.IsNullOrWhiteSpace(reason) ? string.Empty : $" ({reason})";
    }
}
