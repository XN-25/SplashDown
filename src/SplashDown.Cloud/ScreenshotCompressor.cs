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

        if (imageBytes.Length <= thresholdBytes)
        {
            return (imageBytes, mimeType);
        }

        try
        {
            var jpeg = await EncodeJpegAsync(imageBytes);
            if (jpeg is { Length: > 0 } && jpeg.Length < imageBytes.Length)
            {
                return (jpeg, "image/jpeg");
            }
        }
        catch
        {
            // Bitmap codecs are unavailable in some headless hosts; keep PNG.
        }

        return (imageBytes, mimeType);
    }

    private static async Task<byte[]> EncodeJpegAsync(byte[] imageBytes)
    {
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
        using var bitmap = await decoder.GetSoftwareBitmapAsync();

        using var output = new InMemoryRandomAccessStream();
        var properties = new List<KeyValuePair<string, BitmapTypedValue>>
        {
            new(
                "ImageQuality",
                new BitmapTypedValue(JpegQuality / 100f, PropertyType.Single))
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
}
