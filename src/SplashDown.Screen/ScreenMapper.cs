using System.Security.Cryptography;
using System.Text;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Screen;

public class ScreenMapper : IScreenMapper
{
    private const int ButtonMaxLength = 20;

    private readonly IScreenCapture? _screenCapture;
    private readonly IOcrProcessor _ocrProcessor;

    public ScreenMapper(IScreenCapture screenCapture, IOcrProcessor ocrProcessor)
    {
        _screenCapture = screenCapture ?? throw new ArgumentNullException(nameof(screenCapture));
        _ocrProcessor = ocrProcessor ?? throw new ArgumentNullException(nameof(ocrProcessor));
    }

    /// <summary>
    /// Mapping-only constructor for callers that already captured a frame
    /// (for example per-window capture in <see cref="GroundingService"/>).
    /// </summary>
    public ScreenMapper(IOcrProcessor ocrProcessor)
    {
        _ocrProcessor = ocrProcessor ?? throw new ArgumentNullException(nameof(ocrProcessor));
    }

    public async Task<List<UIElement>> GetElementsAsync()
    {
        if (_screenCapture is null)
        {
            throw new InvalidOperationException(
                "This ScreenMapper was created without a screen capture source; use MapAsync instead.");
        }

        var imageBytes = await _screenCapture.CaptureScreenAsync();
        return await MapAsync(imageBytes);
    }

    /// <summary>
    /// Runs the existing OCR processor on already-captured frame bytes and maps
    /// the results to elements. Confidence and source provenance are preserved.
    /// </summary>
    public async Task<List<UIElement>> MapAsync(byte[] imageBytes)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);

        var ocrResults = await _ocrProcessor.ProcessAsync(imageBytes);
        return MapOcrResults(ocrResults);
    }

    public List<UIElement> MapOcrResults(IReadOnlyList<OcrResult> ocrResults)
    {
        ArgumentNullException.ThrowIfNull(ocrResults);

        var elements = new List<UIElement>(ocrResults.Count);
        foreach (var result in ocrResults)
        {
            var box = result.BoundingBox;
            elements.Add(new GroundedElement
            {
                Id = GenerateStableId(result),
                Name = result.Text,
                ControlType = GuessControlType(result.Text),
                BoundingBox = new BoundingBox
                {
                    X = FiniteCoordinate(box.X),
                    Y = FiniteCoordinate(box.Y),
                    Width = FiniteExtent(box.Width),
                    Height = FiniteExtent(box.Height)
                },
                Confidence = FiniteConfidence(result.Confidence),
                Source = "ocr"
            });
        }

        return elements;
    }

    /// <summary>Keeps emitted boxes finite; non-finite measurements fall back to 0.</summary>
    private static double FiniteCoordinate(double value)
    {
        return double.IsFinite(value) ? value : 0d;
    }

    /// <summary>Keeps emitted extents finite and non-negative.</summary>
    private static double FiniteExtent(double value)
    {
        return double.IsFinite(value) ? Math.Max(0d, value) : 0d;
    }

    /// <summary>Clamps confidence to the finite [0,1] range.</summary>
    private static double FiniteConfidence(double value)
    {
        return double.IsFinite(value) ? Math.Clamp(value, 0d, 1d) : 0d;
    }

    private static string GenerateStableId(OcrResult result)
    {
        var box = result.BoundingBox;
        var key = FormattableString.Invariant(
            $"{result.Text}|{box.X}|{box.Y}|{box.Width}|{box.Height}");
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hashBytes)[..12].ToLowerInvariant();
    }

    private static string GuessControlType(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length is > 0 and <= ButtonMaxLength)
        {
            bool hasLetter = false;
            bool allUpper = true;

            foreach (char c in trimmed)
            {
                if (char.IsLetter(c))
                {
                    hasLetter = true;
                    if (!char.IsUpper(c))
                    {
                        allUpper = false;
                        break;
                    }
                }
            }

            if (hasLetter && allUpper)
            {
                return "Button";
            }
        }

        return "TextBlock";
    }
}
