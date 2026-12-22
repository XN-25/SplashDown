using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SplashDown.Screen;

/// <summary>
/// Built-in Windows OCR (<see cref="OcrEngine"/>) over a captured frame.
/// Decodes the PNG bytes to a Bgra8 software bitmap, runs OCR with the user's
/// profile languages, and emits one finite <see cref="OcrResult"/> per text
/// line. Any decode/engine failure yields an empty list instead of throwing.
/// </summary>
public sealed class WindowsOcrProcessor : IOcrProcessor
{
    public async Task<List<OcrResult>> ProcessAsync(byte[] imageBytes)
    {
        var results = new List<OcrResult>();
        if (imageBytes is null || imageBytes.Length == 0)
        {
            return results;
        }

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(imageBytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied);

            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null)
            {
                return results;
            }

            var recognized = await engine.RecognizeAsync(bitmap);
            if (recognized?.Lines is null)
            {
                return results;
            }

            foreach (var line in recognized.Lines)
            {
                if (line is null || string.IsNullOrWhiteSpace(line.Text))
                {
                    continue;
                }

                var minX = double.PositiveInfinity;
                var minY = double.PositiveInfinity;
                var maxX = double.NegativeInfinity;
                var maxY = double.NegativeInfinity;
                var hasBounds = false;

                foreach (var word in line.Words)
                {
                    if (word is null)
                    {
                        continue;
                    }

                    var rect = word.BoundingRect;
                    if (!double.IsFinite(rect.X) ||
                        !double.IsFinite(rect.Y) ||
                        !double.IsFinite(rect.Width) ||
                        !double.IsFinite(rect.Height) ||
                        rect.Width <= 0 ||
                        rect.Height <= 0)
                    {
                        continue;
                    }

                    hasBounds = true;
                    minX = Math.Min(minX, rect.X);
                    minY = Math.Min(minY, rect.Y);
                    maxX = Math.Max(maxX, rect.X + rect.Width);
                    maxY = Math.Max(maxY, rect.Y + rect.Height);
                }

                if (!hasBounds)
                {
                    minX = 0;
                    minY = 0;
                    maxX = 0;
                    maxY = 0;
                }

                results.Add(new OcrResult
                {
                    Text = line.Text.Trim(),
                    BoundingBox = new OcrResult.OcrBoundingBox
                    {
                        X = minX,
                        Y = minY,
                        Width = Math.Max(0d, maxX - minX),
                        Height = Math.Max(0d, maxY - minY)
                    },
                    Confidence = 0.9
                });
            }
        }
        catch
        {
            return results;
        }

        return results;
    }
}
