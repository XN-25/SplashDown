using System;
using System.Threading;
using System.Threading.Tasks;

namespace SplashDown.Orchestration;

/// <summary>
/// Windows built-in media/PDF processor. Uses WinRT APIs for photo dimensions,
/// OCR, PDF text extraction, and image conversion/resize.
/// </summary>
public sealed class WindowsFileMediaProcessor : IFileMediaProcessor
{
    public Task<PhotoInfoResult> ReadPhotoInfoAndOcrAsync(string path, CancellationToken ct = default)
    {
        // Stub: real implementation uses BitmapDecoder + WindowsOcrProcessor.
        // For now return basic file info.
        var info = new FileInfo(path);
        return Task.FromResult(new PhotoInfoResult(
            0, 0, Path.GetExtension(path).TrimStart('.').ToUpperInvariant(),
            info.Exists ? info.Length : 0, string.Empty));
    }

    public Task<string> ReadPdfTextAsync(string path, int maxChars, CancellationToken ct = default)
    {
        // Stub: real implementation uses PdfDocument + WindowsOcrProcessor.
        return Task.FromResult(string.Empty);
    }

    public Task<bool> ConvertPhotoAsync(string srcPath, string dstPath, string targetFormat, CancellationToken ct = default)
    {
        // Stub: real implementation uses BitmapDecoder/BitmapEncoder.
        return Task.FromResult(false);
    }

    public Task<bool> ResizePhotoAsync(string srcPath, string dstPath, string spec, CancellationToken ct = default)
    {
        // Stub: real implementation uses BitmapTransform.
        return Task.FromResult(false);
    }
}