namespace SplashDown.SettleWatcher;

public interface IFrameSource
{
    Task<FrameSample> CaptureAsync();
}
