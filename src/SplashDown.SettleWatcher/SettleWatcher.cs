using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.SettleWatcher;

public class SettleWatcher : ISettleWatcher
{
    private readonly IFrameSource _frameSource;
    private readonly SettleStateMachine _stateMachine;
    private readonly SettleWatcherSettings _settings;

    public SettleWatcher(
        IFrameSource frameSource,
        SettleStateMachine? stateMachine = null,
        SettleWatcherSettings? settings = null)
    {
        _frameSource = frameSource ?? throw new ArgumentNullException(nameof(frameSource));
        _stateMachine = stateMachine ?? new SettleStateMachine();
        _settings = settings ?? new SettleWatcherSettings();
    }

    public async Task<ScreenObservation> WatchAsync()
    {
        var sample = await _frameSource.CaptureAsync();
        return _stateMachine.Classify([sample], _settings);
    }
}
