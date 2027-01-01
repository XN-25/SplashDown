namespace SplashDown.Orchestration;

/// <summary>Result of reading photo info + OCR.</summary>
public sealed record PhotoInfoResult(
    int Width,
    int Height,
    string Format,
    long SizeBytes,
    string OcrText);

/// <summary>Media processor for photos, PDFs, and image conversion.</summary>
public interface IFileMediaProcessor
{
    Task<PhotoInfoResult> ReadPhotoInfoAndOcrAsync(string path, CancellationToken ct = default);
    Task<string> ReadPdfTextAsync(string path, int maxChars, CancellationToken ct = default);
    Task<bool> ConvertPhotoAsync(string srcPath, string dstPath, string targetFormat, CancellationToken ct = default);
    Task<bool> ResizePhotoAsync(string srcPath, string dstPath, string spec, CancellationToken ct = default);
}