using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Screen;

public class ScreenMapper : IScreenMapper
{
    private const int ButtonMaxLength = 20;

    private readonly IScreenCapture _screenCapture;
    private readonly IOcrProcessor _ocrProcessor;

    public ScreenMapper(IScreenCapture screenCapture, IOcrProcessor ocrProcessor)
    {
        _screenCapture = screenCapture ?? throw new ArgumentNullException(nameof(screenCapture));
        _ocrProcessor = ocrProcessor ?? throw new ArgumentNullException(nameof(ocrProcessor));
    }

    public async Task<List<UIElement>> GetElementsAsync()
    {
        var imageBytes = await _screenCapture.CaptureScreenAsync();
        var ocrResults = await _ocrProcessor.ProcessAsync(imageBytes);

        var elements = new List<UIElement>(ocrResults.Count);
        foreach (var result in ocrResults)
        {
            elements.Add(new UIElement
            {
                Id = GenerateStableId(result),
                Name = result.Text,
                ControlType = GuessControlType(result.Text),
                BoundingBox = new BoundingBox
                {
                    X = result.BoundingBox.X,
                    Y = result.BoundingBox.Y,
                    Width = result.BoundingBox.Width,
                    Height = result.BoundingBox.Height
                }
            });
        }

        return elements;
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
