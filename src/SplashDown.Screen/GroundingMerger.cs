using SplashDown.Core.Models;

namespace SplashDown.Screen;

/// <summary>
/// Measurement-only merger: UIA is authoritative. When a UIA box overlaps an
/// OCR box at or above the IoU threshold, the UIA measurement wins (including
/// its Id, raw ControlType, box and confidence) and adopts the OCR text only
/// when the UIA Name is empty. Remaining OCR elements are kept without
/// duplicates, preserving OCR box/confidence.
/// </summary>
public sealed class GroundingMerger
{
    public const double DefaultIouThreshold = 0.5;

    private readonly double _iouThreshold;

    public GroundingMerger(double iouThreshold = DefaultIouThreshold)
    {
        if (!double.IsFinite(iouThreshold) || iouThreshold < 0 || iouThreshold > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(iouThreshold),
                "IoU threshold must be between 0 and 1.");
        }

        _iouThreshold = iouThreshold;
    }

    public double IouThreshold => _iouThreshold;

    public IReadOnlyList<UIElement> Merge(
        IReadOnlyList<UIElement> uia,
        IReadOnlyList<UIElement> ocr)
    {
        ArgumentNullException.ThrowIfNull(uia);
        ArgumentNullException.ThrowIfNull(ocr);

        var uiaElements = uia.Where(element => element is not null).ToList();
        var merged = new List<UIElement>(uiaElements);
        var ocrOnly = new List<UIElement>();

        foreach (var ocrElement in ocr)
        {
            if (ocrElement is null)
            {
                continue;
            }

            var matchIndex = FindBestUiaMatch(uiaElements, ocrElement.BoundingBox, out var bestIoU);
            if (matchIndex >= 0 && bestIoU >= _iouThreshold)
            {
                // UIA wins on overlap. Keep all UIA measurements; only fill an
                // empty UIA name with the OCR text.
                var current = merged[matchIndex];
                if (string.IsNullOrWhiteSpace(current.Name) &&
                    !string.IsNullOrWhiteSpace(ocrElement.Name))
                {
                    merged[matchIndex] = WithName(current, ocrElement.Name);
                }

                continue;
            }

            if (IsDuplicateOcr(ocrOnly, ocrElement))
            {
                continue;
            }

            ocrOnly.Add(ocrElement);
            merged.Add(ocrElement);
        }

        return merged;
    }

    public static double ComputeIoU(BoundingBox a, BoundingBox b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        var ax2 = a.X + a.Width;
        var ay2 = a.Y + a.Height;
        var bx2 = b.X + b.Width;
        var by2 = b.Y + b.Height;

        if (!IsFiniteBox(a) || !IsFiniteBox(b) ||
            !double.IsFinite(ax2) || !double.IsFinite(ay2) ||
            !double.IsFinite(bx2) || !double.IsFinite(by2))
        {
            return 0d;
        }

        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(ax2, bx2);
        var bottom = Math.Min(ay2, by2);

        var intersectionWidth = right - left;
        var intersectionHeight = bottom - top;
        if (intersectionWidth <= 0 || intersectionHeight <= 0)
        {
            return 0d;
        }

        var intersection = intersectionWidth * intersectionHeight;
        var areaA = Math.Max(0d, a.Width) * Math.Max(0d, a.Height);
        var areaB = Math.Max(0d, b.Width) * Math.Max(0d, b.Height);
        var union = areaA + areaB - intersection;
        if (union <= 0 || !double.IsFinite(union) || !double.IsFinite(intersection))
        {
            return 0d;
        }

        var iou = intersection / union;
        return double.IsFinite(iou) ? Math.Clamp(iou, 0d, 1d) : 0d;
    }

    private static bool IsFiniteBox(BoundingBox box)
    {
        return double.IsFinite(box.X) &&
               double.IsFinite(box.Y) &&
               double.IsFinite(box.Width) &&
               double.IsFinite(box.Height);
    }

    private static int FindBestUiaMatch(
        List<UIElement> uiaElements,
        BoundingBox box,
        out double bestIoU)
    {
        var bestIndex = -1;
        bestIoU = 0d;

        for (var i = 0; i < uiaElements.Count; i++)
        {
            var iou = ComputeIoU(uiaElements[i].BoundingBox, box);
            if (iou > bestIoU)
            {
                bestIoU = iou;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    private bool IsDuplicateOcr(List<UIElement> acceptedOcr, UIElement candidate)
    {
        foreach (var existing in acceptedOcr)
        {
            if (ComputeIoU(existing.BoundingBox, candidate.BoundingBox) >= _iouThreshold)
            {
                return true;
            }

            if (!string.IsNullOrEmpty(existing.Id) &&
                string.Equals(existing.Id, candidate.Id, StringComparison.Ordinal) &&
                string.Equals(existing.Name, candidate.Name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static UIElement WithName(UIElement element, string name)
    {
        return element is GroundedElement grounded
            ? grounded with { Name = name }
            : element with { Name = name };
    }
}
