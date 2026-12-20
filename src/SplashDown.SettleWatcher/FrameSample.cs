namespace SplashDown.SettleWatcher;

public record FrameSample
{
    public long TimestampMs { get; init; }
    public double MotionScore { get; init; }
    public double MotionAreaFraction { get; init; }
    public bool IsSystemBusy { get; init; }
}
