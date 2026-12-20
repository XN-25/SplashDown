namespace SplashDown.Screen;

public interface IScreenCapture
{
    Task<byte[]> CaptureScreenAsync();
}
