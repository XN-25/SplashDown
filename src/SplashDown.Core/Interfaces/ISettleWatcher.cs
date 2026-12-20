using SplashDown.Core.Models;

namespace SplashDown.Core.Interfaces;

public interface ISettleWatcher
{
    Task<ScreenObservation> WatchAsync();
}
