using SplashDown.Core.Models;

namespace SplashDown.Screen;

/// <summary>Measurement-only UIA source: raw names, raw control types, rects.</summary>
public interface IUiaSource
{
    IReadOnlyList<UIElement> Ground(IntPtr hwnd);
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
}

/// <summary>
/// Real UIA tree walk via Windows UI Automation. Purely measurement-only:
/// name, raw ControlType programmatic name, AutomationId and bounding rect.
/// </summary>
public sealed class Win32UiaSource : IUiaSource
{
    public IReadOnlyList<UIElement> Ground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return Array.Empty<UIElement>();
        }

        var elements = new List<UIElement>();
        try
        {
            var root = System.Windows.Automation.AutomationElement.FromHandle(hwnd);
            if (root is null)
            {
                return elements;
            }

            var walker = System.Windows.Automation.TreeWalker.RawViewWalker;
            var pending = new Stack<System.Windows.Automation.AutomationElement>();
            pending.Push(root);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                try
                {
                    var info = current.Current;
                    var bounds = info.BoundingRectangle;
                    var automationId = info.AutomationId ?? string.Empty;
                    var controlType = info.ControlType?.ProgrammaticName ?? string.Empty;
                    var name = info.Name ?? string.Empty;

                    var index = elements.Count;
                    elements.Add(new GroundedElement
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
                        Confidence = 1d,
                        Source = "uia"
                    });
                }
                catch
                {
                    // Element disappeared or is not readable; skip it.
                }

                try
                {
                    var child = walker.GetFirstChild(current);
                    while (child is not null)
                    {
                        pending.Push(child);
                        child = walker.GetNextSibling(child);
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
}
