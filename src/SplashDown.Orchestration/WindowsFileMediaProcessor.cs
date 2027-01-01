using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using SplashDown.Screen;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SplashDown.Orchestration;

/// <summary>
/// Windows built-in media/PDF processor. Uses WinRT APIs for photo dimensions,
/// OCR, PDF text extraction, and image conversion/resize.
/// </summary>
public sealed class WindowsFileMediaProcessor : IFileMediaProcessor
{
    private const int MaxPdfPages = 5;

    public async Task<PhotoInfoResult> ReadPhotoInfoAndOcrAsync(
        string path,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var format = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        long size = 0;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                size = info.Length;
            }
        }
        catch
        {
            // Best-effort metadata; unreadable input returns safe defaults.
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new PhotoInfoResult(0, 0, format, size, string.Empty);
        }

        int width = 0;
        int height = 0;
        try
        {
            using var stream = await CreateStreamAsync(bytes).ConfigureAwait(false);
            var decoder = await BitmapDecoder
                .CreateAsync(stream)
                .AsTask()
                .ConfigureAwait(false);
            width = (int)decoder.PixelWidth;
            height = (int)decoder.PixelHeight;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            width = 0;
            height = 0;
        }

        var ocrText = await OcrBytesAsync(bytes, ct).ConfigureAwait(false);
        return new PhotoInfoResult(width, height, format, size, ocrText);
    }

    public async Task<string> ReadPdfTextAsync(
        string path,
        int maxChars,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (maxChars <= 0)
        {
            return string.Empty;
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }

        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        var pages = new List<string>();
        try
        {
            using var stream = await CreateStreamAsync(bytes).ConfigureAwait(false);
            var document = await PdfDocument
                .LoadFromStreamAsync(stream)
                .AsTask()
                .ConfigureAwait(false);
            if (document is null)
            {
                return string.Empty;
            }

            var pageCount = (int)Math.Min(document.PageCount, (uint)MaxPdfPages);
            for (uint index = 0; index < pageCount; index++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var page = document.GetPage(index);
                    using var output = new InMemoryRandomAccessStream();
                    await page
                        .RenderToStreamAsync(output)
                        .AsTask()
                        .ConfigureAwait(false);
                    var imageBytes = await ReadStreamBytesAsync(output).ConfigureAwait(false);
                    var text = await OcrBytesAsync(imageBytes, ct).ConfigureAwait(false);
                    pages.Add($"Page {index + 1}:\n{text}");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    pages.Add($"Page {index + 1}:\n");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }

        var combined = string.Join("\n\n", pages);
        return combined.Length > maxChars ? combined[..maxChars] : combined;
    }

    public async Task<bool> ConvertPhotoAsync(
        string srcPath,
        string dstPath,
        string targetFormat,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var format = NormalizeFormat(targetFormat);
        if (format.Length == 0)
        {
            format = NormalizeFormat(Path.GetExtension(dstPath));
        }

        if (!TryGetEncoderId(format, out var encoderId))
        {
            return false;
        }

        byte[] sourceBytes;
        try
        {
            sourceBytes = await File.ReadAllBytesAsync(srcPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        try
        {
            using var input = await CreateStreamAsync(sourceBytes).ConfigureAwait(false);
            var decoder = await BitmapDecoder
                .CreateAsync(input)
                .AsTask()
                .ConfigureAwait(false);
            using var bitmap = await decoder
                .GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied)
                .AsTask()
                .ConfigureAwait(false);
            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder
                .CreateAsync(encoderId, output)
                .AsTask()
                .ConfigureAwait(false);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync().AsTask().ConfigureAwait(false);
            var outputBytes = await ReadStreamBytesAsync(output).ConfigureAwait(false);
            if (outputBytes.Length == 0)
            {
                return false;
            }

            return await WriteOutputAsync(dstPath, outputBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ResizePhotoAsync(
        string srcPath,
        string dstPath,
        string spec,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var format = NormalizeFormat(Path.GetExtension(dstPath));
        if (!TryGetEncoderId(format, out var encoderId))
        {
            return false;
        }

        byte[] sourceBytes;
        try
        {
            sourceBytes = await File.ReadAllBytesAsync(srcPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        try
        {
            using var input = await CreateStreamAsync(sourceBytes).ConfigureAwait(false);
            var decoder = await BitmapDecoder
                .CreateAsync(input)
                .AsTask()
                .ConfigureAwait(false);
            var dimensions = ParseResizeDimensions(
                spec,
                (int)decoder.PixelWidth,
                (int)decoder.PixelHeight);
            if (dimensions is null)
            {
                return false;
            }

            var (targetWidth, targetHeight) = dimensions.Value;
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)targetWidth,
                ScaledHeight = (uint)targetHeight,
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            using var bitmap = await decoder
                .GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage)
                .AsTask()
                .ConfigureAwait(false);
            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder
                .CreateAsync(encoderId, output)
                .AsTask()
                .ConfigureAwait(false);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync().AsTask().ConfigureAwait(false);
            var outputBytes = await ReadStreamBytesAsync(output).ConfigureAwait(false);
            if (outputBytes.Length == 0)
            {
                return false;
            }

            return await WriteOutputAsync(dstPath, outputBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    internal static (int Width, int Height)? ParseResizeDimensions(
        string spec,
        int srcWidth,
        int srcHeight)
    {
        if (string.IsNullOrWhiteSpace(spec) || srcWidth <= 0 || srcHeight <= 0)
        {
            return null;
        }

        var text = spec.Trim().ToLowerInvariant();
        if (text.EndsWith('%'))
        {
            if (!double.TryParse(
                    text[..^1].Trim(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var percent) ||
                !double.IsFinite(percent) ||
                percent <= 0)
            {
                return null;
            }

            var scaledWidth = (int)Math.Round(
                srcWidth * percent / 100d,
                MidpointRounding.AwayFromZero);
            var scaledHeight = (int)Math.Round(
                srcHeight * percent / 100d,
                MidpointRounding.AwayFromZero);
            return (Math.Max(1, scaledWidth), Math.Max(1, scaledHeight));
        }

        if (text.StartsWith("width=", StringComparison.Ordinal) ||
            text.StartsWith("w=", StringComparison.Ordinal))
        {
            var equals = text.IndexOf('=');
            if (!int.TryParse(
                    text[(equals + 1)..].Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var width) ||
                width <= 0)
            {
                return null;
            }

            var height = (int)Math.Round(
                srcHeight * (double)width / srcWidth,
                MidpointRounding.AwayFromZero);
            return (Math.Max(1, width), Math.Max(1, height));
        }

        if (text.StartsWith("height=", StringComparison.Ordinal) ||
            text.StartsWith("h=", StringComparison.Ordinal))
        {
            var equals = text.IndexOf('=');
            if (!int.TryParse(
                    text[(equals + 1)..].Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var height) ||
                height <= 0)
            {
                return null;
            }

            var width = (int)Math.Round(
                srcWidth * (double)height / srcHeight,
                MidpointRounding.AwayFromZero);
            return (Math.Max(1, width), Math.Max(1, height));
        }

        var separator = text.IndexOfAny(['x', '*']);
        if (separator > 0)
        {
            var left = text[..separator].Trim();
            var right = text[(separator + 1)..].Trim();
            if (int.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) &&
                int.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height) &&
                width > 0 &&
                height > 0)
            {
                return (width, height);
            }
        }

        return null;
    }

    private static string NormalizeFormat(string? format)
    {
        return string.IsNullOrWhiteSpace(format)
            ? string.Empty
            : format.Trim().TrimStart('.').ToLowerInvariant();
    }

    private static bool TryGetEncoderId(string format, out Guid encoderId)
    {
        switch (format)
        {
            case "png":
                encoderId = BitmapEncoder.PngEncoderId;
                return true;
            case "jpg":
            case "jpeg":
                encoderId = BitmapEncoder.JpegEncoderId;
                return true;
            case "bmp":
                encoderId = BitmapEncoder.BmpEncoderId;
                return true;
            case "gif":
                encoderId = BitmapEncoder.GifEncoderId;
                return true;
            case "tif":
            case "tiff":
                encoderId = BitmapEncoder.TiffEncoderId;
                return true;
            default:
                encoderId = Guid.Empty;
                return false;
        }
    }

    private static async Task<InMemoryRandomAccessStream> CreateStreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask().ConfigureAwait(false);
            await writer.FlushAsync().AsTask().ConfigureAwait(false);
            writer.DetachStream();
        }

        stream.Seek(0);
        return stream;
    }

    private static async Task<byte[]> ReadStreamBytesAsync(IRandomAccessStream stream)
    {
        var size = stream.Size;
        if (size == 0 || size > int.MaxValue)
        {
            return Array.Empty<byte>();
        }

        stream.Seek(0);
        var bytes = new byte[(int)size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        uint loaded = 0;
        while (loaded < size)
        {
            var chunk = await reader
                .LoadAsync((uint)(size - loaded))
                .AsTask()
                .ConfigureAwait(false);
            if (chunk == 0)
            {
                break;
            }

            loaded += chunk;
        }

        reader.ReadBytes(bytes);
        return bytes;
    }

    private static async Task<string> OcrBytesAsync(byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var results = await new WindowsOcrProcessor()
                .ProcessAsync(bytes)
                .ConfigureAwait(false);
            if (results is null || results.Count == 0)
            {
                return string.Empty;
            }

            return string.Join(
                "\n",
                results
                    .Where(result => result is not null && !string.IsNullOrWhiteSpace(result.Text))
                    .Select(result => result.Text));
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<bool> WriteOutputAsync(
        string dstPath,
        byte[] bytes,
        CancellationToken ct)
    {
        try
        {
            var directory = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllBytesAsync(dstPath, bytes, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
}
