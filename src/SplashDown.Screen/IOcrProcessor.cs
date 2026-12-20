namespace SplashDown.Screen;

public interface IOcrProcessor
{
    Task<List<OcrResult>> ProcessAsync(byte[] imageBytes);
}
