using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SplashDown.Cloud;

/// <summary>
/// Re-encodes oversized PNG screenshots to compact JPEG before they go to a
/// provider, keeping request payloads and latency bounded. Any codec failure
/// (for example in a headless test host) falls back to the original bytes.
/// </summary>
public static class ScreenshotCompressor
{
    public const int DefaultThresholdBytes = 350 * 1024;
    public const int LiveThresholdBytes = 400 * 1024;
    public const int DecisionMaxWidth = 1280;
    public const int DecisionJpegQuality = 72;

    private const int JpegQuality = 78;

    public static async Task<(byte[] Bytes, string MimeType)> CompressIfNeededAsync(
        byte[]? imageBytes,
        string mimeType = "image/png",
        int thresholdBytes = DefaultThresholdBytes)
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            return (imageBytes ?? Array.Empty<byte>(), mimeType);
        }

        var detectedMime = DetectMimeType(imageBytes, mimeType);
        if (imageBytes.Length <= thresholdBytes)
        {
            return (imageBytes, detectedMime);
        }

        try
        {
            var jpeg = await EncodeJpegAsync(imageBytes, maxWidth: 0, JpegQuality, CancellationToken.None);
            if (jpeg is { Length: > 0 } && jpeg.Length < imageBytes.Length)
            {
                return (jpeg, "image/jpeg");
            }
        }
        catch
        {
            // Bitmap codecs are unavailable in some headless hosts; keep PNG.
        }

        return (imageBytes, detectedMime);
    }

    /// <summary>
    /// Decision 2 evidence images: always re-encode valid PNG captures as
    /// max-1280px wide JPEG at quality 72 to cut vision token cost and latency.
    /// Synthetic or undecodable bytes fall back to the original PNG.
    /// </summary>
    public static async Task<(byte[] Bytes, string MimeType)> EncodeForDecisionAsync(
        byte[]? imageBytes,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (imageBytes is null || imageBytes.Length == 0)
        {
            return (imageBytes ?? Array.Empty<byte>(), "image/png");
        }

        if (!HasPngSignature(imageBytes))
        {
            return (imageBytes, DetectMimeType(imageBytes, "image/png"));
        }

        try
        {
            var jpeg = await EncodeJpegAsync(
                    imageBytes,
                    DecisionMaxWidth,
                    DecisionJpegQuality,
                    ct)
                .ConfigureAwait(false);
            if (jpeg is { Length: > 0 })
            {
                return (jpeg, "image/jpeg");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep the original PNG when WIC is unavailable.
        }

        return (imageBytes, "image/png");
    }

    /// <summary>
    /// Sniffs PNG/JPEG magic bytes so annotated JPEG screenshots carry the
    /// correct MIME type even when they are under the compression threshold.
    /// </summary>
    public static string DetectMimeType(byte[]? imageBytes, string fallback = "image/png")
    {
        if (imageBytes is { Length: >= 3 } &&
            imageBytes[0] == 0xFF &&
            imageBytes[1] == 0xD8 &&
            imageBytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (HasPngSignature(imageBytes))
        {
            return "image/png";
        }

        return fallback;
    }

    private static bool HasPngSignature(byte[]? bytes)
    {
        return bytes is { Length: >= 8 } &&
               bytes[0] == 0x89 &&
               bytes[1] == 0x50 &&
               bytes[2] == 0x4E &&
               bytes[3] == 0x47 &&
               bytes[4] == 0x0D &&
               bytes[5] == 0x0A &&
               bytes[6] == 0x1A &&
               bytes[7] == 0x0A;
    }

    private static async Task<byte[]> EncodeJpegAsync(
        byte[] imageBytes,
        int maxWidth,
        int quality,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(imageBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        input.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(input);
        using var bitmap = await DecodeSoftwareBitmapAsync(decoder, maxWidth);
        ct.ThrowIfCancellationRequested();

        using var output = new InMemoryRandomAccessStream();
        var properties = new List<KeyValuePair<string, BitmapTypedValue>>
        {
            new(
                "ImageQuality",
                new BitmapTypedValue(quality / 100f, PropertyType.Single))
        };
        var encoder = await BitmapEncoder.CreateAsync(
            BitmapEncoder.JpegEncoderId,
            output,
            properties);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();

        var size = output.Size;
        if (size == 0 || size > int.MaxValue)
        {
            return Array.Empty<byte>();
        }

        output.Seek(0);
        var bytes = new byte[(int)size];
        using var reader = new DataReader(output.GetInputStreamAt(0));
        await reader.LoadAsync((uint)size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static async Task<SoftwareBitmap> DecodeSoftwareBitmapAsync(
        BitmapDecoder decoder,
        int maxWidth)
    {
        if (maxWidth > 0 && decoder.PixelWidth > (uint)maxWidth)
        {
            var scaledWidth = (uint)maxWidth;
            var scaledHeight = (uint)Math.Max(
                1,
                (int)Math.Round(
                    decoder.PixelHeight * (double)maxWidth / decoder.PixelWidth,
                    MidpointRounding.AwayFromZero));
            return await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Rgba8,
                BitmapAlphaMode.Straight,
                new BitmapTransform
                {
                    ScaledWidth = scaledWidth,
                    ScaledHeight = scaledHeight,
                    InterpolationMode = BitmapInterpolationMode.Fant
                },
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);
        }

        return await decoder.GetSoftwareBitmapAsync();
    }
}
