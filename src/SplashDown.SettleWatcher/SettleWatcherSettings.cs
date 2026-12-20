namespace SplashDown.SettleWatcher;

public class SettleWatcherSettings
{
    public int QuietMs { get; set; } = 500;
    public int BudgetMs { get; set; } = 8000;
    public double MotionThreshold { get; set; } = 0.02;
    public double LoadingAreaMaxFraction { get; set; } = 0.03;
    public int NoChangeGraceMs { get; set; } = 1500;
    public int SampleIntervalMs { get; set; } = 125;
}
