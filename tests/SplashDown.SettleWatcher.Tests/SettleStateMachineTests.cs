using SplashDown.Core.Models;

namespace SplashDown.SettleWatcher.Tests;

public class SettleStateMachineTests
{
    private readonly SettleStateMachine _machine = new();
    private readonly SettleWatcherSettings _settings = new();

    [Fact]
    public void Settings_HaveExpectedDefaults()
    {
        var settings = new SettleWatcherSettings();

        Assert.Equal(500, settings.QuietMs);
        Assert.Equal(8000, settings.BudgetMs);
        Assert.Equal(0.02, settings.MotionThreshold);
        Assert.Equal(0.03, settings.LoadingAreaMaxFraction);
        Assert.Equal(1500, settings.NoChangeGraceMs);
        Assert.Equal(125, settings.SampleIntervalMs);
    }

    [Fact]
    public void Classify_EmptySamples_ReturnsLoading()
    {
        var result = _machine.Classify([], _settings);

        Assert.Equal(ScreenStatus.Loading, result.Status);
        Assert.Equal(0, result.ElapsedMs);
    }

    [Fact]
    public void Classify_SpanExceedsBudget_ReturnsTimeout()
    {
        var samples = new List<FrameSample>
        {
            new() { TimestampMs = 0, MotionScore = 0.0, MotionAreaFraction = 0.0, IsSystemBusy = false },
            new() { TimestampMs = 8125, MotionScore = 0.0, MotionAreaFraction = 0.0, IsSystemBusy = false }
        };

        var result = _machine.Classify(samples, _settings);

        Assert.Equal(ScreenStatus.Timeout, result.Status);
        Assert.Equal(8125, result.ElapsedMs);
    }

    [Fact]
    public void Classify_LargeSustainedMotion_ReturnsUnstable()
    {
        var samples = new List<FrameSample>
        {
            new() { TimestampMs = 0, MotionScore = 0.5, MotionAreaFraction = 0.4 },
            new() { TimestampMs = 125, MotionScore = 0.6, MotionAreaFraction = 0.45 },
            new() { TimestampMs = 250, MotionScore = 0.55, MotionAreaFraction = 0.5 },
            new() { TimestampMs = 375, MotionScore = 0.5, MotionAreaFraction = 0.4 },
            new() { TimestampMs = 500, MotionScore = 0.65, MotionAreaFraction = 0.45 }
        };

        var result = _machine.Classify(samples, _settings);

        Assert.Equal(ScreenStatus.Unstable, result.Status);
        Assert.Equal(500, result.ElapsedMs);
    }

    [Fact]
    public void Classify_SmallAreaMotionSpinner_ReturnsLoading()
    {
        var samples = new List<FrameSample>
        {
            new() { TimestampMs = 0, MotionScore = 0.1, MotionAreaFraction = 0.01 },
            new() { TimestampMs = 250, MotionScore = 0.1, MotionAreaFraction = 0.02 },
            new() { TimestampMs = 600, MotionScore = 0.1, MotionAreaFraction = 0.03 }
        };

        var result = _machine.Classify(samples, _settings);

        Assert.Equal(ScreenStatus.Loading, result.Status);
        Assert.Equal(600, result.ElapsedMs);
    }

    [Fact]
    public void Classify_NormalSettle_ReturnsSettled()
    {
        var samples = new List<FrameSample>
        {
            new() { TimestampMs = 0, MotionScore = 0.4, MotionAreaFraction = 0.3 },
            new() { TimestampMs = 125, MotionScore = 0.01, MotionAreaFraction = 0.0 },
            new() { TimestampMs = 375, MotionScore = 0.0, MotionAreaFraction = 0.0 },
            new() { TimestampMs = 625, MotionScore = 0.0, MotionAreaFraction = 0.0 }
        };

        var result = _machine.Classify(samples, _settings);

        Assert.Equal(ScreenStatus.Settled, result.Status);
        Assert.Equal(625, result.ElapsedMs);
    }

    [Fact]
    public void Classify_SlowOrFrozenApp_NoMotionAndBusy_ReturnsLoading()
    {
        var samples = new List<FrameSample>
        {
            new() { TimestampMs = 0, MotionScore = 0.0, MotionAreaFraction = 0.0, IsSystemBusy = true },
            new() { TimestampMs = 1600, MotionScore = 0.0, MotionAreaFraction = 0.0, IsSystemBusy = true }
        };

        var result = _machine.Classify(samples, _settings);

        Assert.Equal(ScreenStatus.Loading, result.Status);
        Assert.Equal(1600, result.ElapsedMs);
    }

    [Fact]
    public void Classify_ClickDidNothing_PastGraceAndNotBusy_ReturnsNoChange()
    {
        var samples = new List<FrameSample>
        {
            new() { TimestampMs = 0, MotionScore = 0.0, MotionAreaFraction = 0.0, IsSystemBusy = false },
            new() { TimestampMs = 1500, MotionScore = 0.0, MotionAreaFraction = 0.0, IsSystemBusy = false }
        };

        var result = _machine.Classify(samples, _settings);

        Assert.Equal(ScreenStatus.NoChange, result.Status);
        Assert.Equal(1500, result.ElapsedMs);
    }

    [Fact]
    public void Classify_NoMotionBeforeGrace_ReturnsLoading()
    {
        var samples = new List<FrameSample>
        {
            new() { TimestampMs = 0, MotionScore = 0.0, MotionAreaFraction = 0.0, IsSystemBusy = false },
            new() { TimestampMs = 500, MotionScore = 0.0, MotionAreaFraction = 0.0, IsSystemBusy = false }
        };

        var result = _machine.Classify(samples, _settings);

        Assert.Equal(ScreenStatus.Loading, result.Status);
        Assert.Equal(500, result.ElapsedMs);
    }

    [Fact]
    public void Classify_MotionThenShortQuiet_ReturnsLoading()
    {
        var samples = new List<FrameSample>
        {
            new() { TimestampMs = 0, MotionScore = 0.3, MotionAreaFraction = 0.2 },
            new() { TimestampMs = 125, MotionScore = 0.0, MotionAreaFraction = 0.0 },
            new() { TimestampMs = 375, MotionScore = 0.0, MotionAreaFraction = 0.0 }
        };

        var result = _machine.Classify(samples, _settings);

        Assert.Equal(ScreenStatus.Loading, result.Status);
        Assert.Equal(375, result.ElapsedMs);
    }

    [Fact]
    public async Task SettleWatcher_WatchAsync_UsesFrameSourceAndReturnsObservation()
    {
        var watcher = new SettleWatcher(new StubFrameSource(new FrameSample
        {
            TimestampMs = 100,
            MotionScore = 0.0,
            MotionAreaFraction = 0.0,
            IsSystemBusy = true
        }));

        var result = await watcher.WatchAsync();

        Assert.Equal(ScreenStatus.Loading, result.Status);
    }

    private sealed class StubFrameSource(FrameSample sample) : IFrameSource
    {
        public Task<FrameSample> CaptureAsync() => Task.FromResult(sample);
    }
}
